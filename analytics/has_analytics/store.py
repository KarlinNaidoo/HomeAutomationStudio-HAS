"""TimescaleDB storage. Falls back to an in-memory store for tests and single-box dev without a database."""

from __future__ import annotations

import bisect
from collections import defaultdict
from datetime import datetime
from typing import Protocol, Sequence

from .events import StateRow

SCHEMA = """
CREATE EXTENSION IF NOT EXISTS timescaledb;
CREATE TABLE IF NOT EXISTS state_history (
    time        TIMESTAMPTZ      NOT NULL,
    device_id   TEXT             NOT NULL,
    capability  TEXT             NOT NULL,
    value_num   DOUBLE PRECISION,
    value_text  TEXT
);
SELECT create_hypertable('state_history', by_range('time'), if_not_exists => TRUE);
CREATE INDEX IF NOT EXISTS state_history_dev_cap_time ON state_history (device_id, capability, time DESC);
ALTER TABLE state_history SET (
    timescaledb.compress,
    timescaledb.compress_segmentby = 'device_id, capability'
);
SELECT add_compression_policy('state_history', INTERVAL '7 days', if_not_exists => TRUE);
SELECT add_retention_policy('state_history', INTERVAL '2 years', if_not_exists => TRUE);
"""


class Store(Protocol):
    async def write(self, rows: Sequence[StateRow]) -> None: ...
    async def history(self, device_id: str, capability: str, since: datetime, bucket_seconds: int | None) -> list[dict]: ...
    async def energy_kwh(self, device_id: str, capability: str, since: datetime) -> float | None: ...
    async def energy_daily(self, device_id: str, capability: str, days: int, tz: str) -> list[dict]: ...
    async def close(self) -> None: ...


def consumed(values: Sequence[float]) -> float:
    """Energy used according to a cumulative counter: the sum of positive steps. A step down means the
    device's counter was reset (power loss, firmware update), so it adds nothing instead of cancelling
    out everything counted before it."""
    return sum(max(b - a, 0.0) for a, b in zip(values, values[1:]))


def _day_keys(days: int, tz: str) -> list[str]:
    from datetime import datetime, timedelta
    from zoneinfo import ZoneInfo

    today = datetime.now(ZoneInfo(tz)).date()
    return [(today - timedelta(days=i)).isoformat() for i in range(days - 1, -1, -1)]


class MemoryStore:
    def __init__(self) -> None:
        self._series: dict[tuple[str, str], list[StateRow]] = defaultdict(list)

    async def write(self, rows: Sequence[StateRow]) -> None:
        for r in rows:
            series = self._series[(r.device_id, r.capability)]
            bisect.insort(series, r, key=lambda x: x.time)

    async def history(self, device_id: str, capability: str, since: datetime, bucket_seconds: int | None) -> list[dict]:
        points = [r for r in self._series.get((device_id, capability), []) if r.time >= since]
        if not bucket_seconds:
            return [{"time": r.time.isoformat(), "value": r.value_num if r.value_num is not None else r.value_text} for r in points]
        buckets: dict[int, list[float]] = defaultdict(list)
        for r in points:
            if r.value_num is not None:
                buckets[int(r.time.timestamp()) // bucket_seconds * bucket_seconds].append(r.value_num)
        return [
            {"time": datetime.fromtimestamp(b, tz=since.tzinfo).isoformat(), "value": sum(v) / len(v), "min": min(v), "max": max(v)}
            for b, v in sorted(buckets.items())
        ]

    async def energy_kwh(self, device_id: str, capability: str, since: datetime) -> float | None:
        pts = [r.value_num for r in self._series.get((device_id, capability), []) if r.time >= since and r.value_num is not None]
        return consumed(pts) if pts else None

    async def energy_daily(self, device_id: str, capability: str, days: int, tz: str) -> list[dict]:
        from zoneinfo import ZoneInfo

        zone = ZoneInfo(tz)
        per_day: dict[str, list[float]] = defaultdict(list)
        for r in self._series.get((device_id, capability), []):
            if r.value_num is not None:
                per_day[r.time.astimezone(zone).date().isoformat()].append(r.value_num)
        return [{"date": d, "kwh": round(consumed(per_day[d]), 4) if per_day.get(d) else 0.0} for d in _day_keys(days, tz)]

    async def close(self) -> None:
        return None


class TimescaleStore:
    def __init__(self, pool) -> None:
        self._pool = pool

    @classmethod
    async def connect(cls, dsn: str) -> "TimescaleStore":
        import asyncpg

        pool = await asyncpg.create_pool(dsn, min_size=1, max_size=5)
        async with pool.acquire() as con:
            await con.execute(SCHEMA)
        return cls(pool)

    async def write(self, rows: Sequence[StateRow]) -> None:
        if not rows:
            return
        async with self._pool.acquire() as con:
            # COPY is an order of magnitude faster than INSERT for batches.
            await con.copy_records_to_table(
                "state_history",
                records=[(r.time, r.device_id, r.capability, r.value_num, r.value_text) for r in rows],
                columns=["time", "device_id", "capability", "value_num", "value_text"],
            )

    async def history(self, device_id: str, capability: str, since: datetime, bucket_seconds: int | None) -> list[dict]:
        async with self._pool.acquire() as con:
            if bucket_seconds:
                recs = await con.fetch(
                    """SELECT time_bucket(make_interval(secs => $4), time) AS b,
                              avg(value_num) AS v, min(value_num) AS lo, max(value_num) AS hi
                       FROM state_history
                       WHERE device_id = $1 AND capability = $2 AND time >= $3 AND value_num IS NOT NULL
                       GROUP BY b ORDER BY b""",
                    device_id, capability, since, float(bucket_seconds),
                )
                return [{"time": r["b"].isoformat(), "value": r["v"], "min": r["lo"], "max": r["hi"]} for r in recs]
            recs = await con.fetch(
                """SELECT time, value_num, value_text FROM state_history
                   WHERE device_id = $1 AND capability = $2 AND time >= $3 ORDER BY time LIMIT 10000""",
                device_id, capability, since,
            )
            return [{"time": r["time"].isoformat(), "value": r["value_num"] if r["value_num"] is not None else r["value_text"]} for r in recs]

    async def energy_kwh(self, device_id: str, capability: str, since: datetime) -> float | None:
        async with self._pool.acquire() as con:
            # Sum of positive steps between consecutive readings, so a counter reset is not a negative jump.
            v = await con.fetchval(
                """SELECT CASE WHEN count(*) = 0 THEN NULL ELSE coalesce(sum(greatest(delta, 0)), 0) END FROM (
                       SELECT value_num - lag(value_num) OVER (ORDER BY time) AS delta
                       FROM state_history
                       WHERE device_id=$1 AND capability=$2 AND time >= $3 AND value_num IS NOT NULL
                   ) s""",
                device_id, capability, since,
            )
            return float(v) if v is not None else None

    async def energy_daily(self, device_id: str, capability: str, days: int, tz: str) -> list[dict]:
        async with self._pool.acquire() as con:
            recs = await con.fetch(
                """SELECT d, sum(greatest(delta, 0)) AS kwh FROM (
                       SELECT to_char(time AT TIME ZONE $4, 'YYYY-MM-DD') AS d,
                              value_num - lag(value_num) OVER (
                                  PARTITION BY to_char(time AT TIME ZONE $4, 'YYYY-MM-DD') ORDER BY time) AS delta
                       FROM state_history
                       WHERE device_id = $1 AND capability = $2 AND value_num IS NOT NULL
                         AND time >= now() - make_interval(days => $3)
                   ) s
                   GROUP BY d""",
                device_id, capability, days + 1, tz,
            )
        by_day = {r["d"]: float(r["kwh"] or 0) for r in recs}
        return [{"date": d, "kwh": round(by_day.get(d, 0.0), 4)} for d in _day_keys(days, tz)]

    async def close(self) -> None:
        await self._pool.close()
