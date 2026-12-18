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
    async def close(self) -> None: ...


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
        return (max(pts) - min(pts)) if pts else None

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
            v = await con.fetchval(
                "SELECT max(value_num) - min(value_num) FROM state_history WHERE device_id=$1 AND capability=$2 AND time >= $3",
                device_id, capability, since,
            )
            return float(v) if v is not None else None

    async def close(self) -> None:
        await self._pool.close()
