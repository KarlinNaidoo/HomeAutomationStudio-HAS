"""TimescaleDB storage. Falls back to an in-memory store for tests and single-box dev without a database."""

from __future__ import annotations

import bisect
from collections import defaultdict
from contextlib import asynccontextmanager
from datetime import datetime, timedelta
from datetime import time as dtime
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


#: Plausibility cap for energy counters: no household meter draws more than this, so a larger step between two
#: readings is a glitch (corrupt reading, counter swapped) and is ignored.
MAX_KW = 25.0

#: How long a query may wait for a database connection / take before failing instead of hanging a request.
ACQUIRE_TIMEOUT = 5.0
COMMAND_TIMEOUT = 15.0


class StoreUnavailable(Exception):
    """The database could not be reached or did not answer in time."""


#: A counter that drops below this fraction of its previous value was reset; a smaller drop is not a reset.
RESET_FRACTION = 0.5


def energy_step(a: float, b: float, hours: float, max_kw: float = MAX_KW) -> float:
    """Energy between two readings of a cumulative kWh counter. A step down to less than half the previous value
    is a real reset (firmware update, counter cleared) and counts ``b`` since; a smaller step down is Tasmota
    restoring a slightly older total after a power loss and counts nothing. A step larger than ``max_kw`` could
    deliver in the elapsed time is implausible and counts nothing."""
    if b >= a:
        delta = b - a
    elif b < RESET_FRACTION * a:
        delta = b
    else:
        delta = 0.0
    return delta if delta <= max_kw * max(hours, 0.0) else 0.0


def consumed(points: Sequence[tuple[datetime, float]], max_kw: float = MAX_KW) -> float:
    """Energy used according to a series of (time, counter) readings in time order."""
    return sum(energy_step(a, b, (tb - ta).total_seconds() / 3600, max_kw) for (ta, a), (tb, b) in zip(points, points[1:]))


def _window_points(series: Sequence[StateRow], since: datetime) -> list[tuple[datetime, float]]:
    """Numeric readings from ``since`` on, preceded by the last reading before it, so the step across the window
    start is counted (and attributed to the window)."""
    numeric = [(r.time, r.value_num) for r in series if r.value_num is not None]
    i = bisect.bisect_left(numeric, since, key=lambda p: p[0])
    return numeric[max(i - 1, 0):]


def _window_start(days: int, tz: str) -> datetime:
    """Local midnight at the start of the oldest of the last ``days`` days."""
    from zoneinfo import ZoneInfo

    zone = ZoneInfo(tz)
    first = datetime.now(zone).date() - timedelta(days=days - 1)
    return datetime.combine(first, dtime.min, tzinfo=zone)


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
        pts = _window_points(self._series.get((device_id, capability), []), since)
        if not any(t >= since for t, _ in pts):
            return None
        return consumed(pts)

    async def energy_daily(self, device_id: str, capability: str, days: int, tz: str) -> list[dict]:
        from zoneinfo import ZoneInfo

        zone = ZoneInfo(tz)
        pts = _window_points(self._series.get((device_id, capability), []), _window_start(days, tz))
        per_day: dict[str, float] = defaultdict(float)
        for (ta, a), (tb, b) in zip(pts, pts[1:]):
            # Each step belongs to the day of the later reading.
            per_day[tb.astimezone(zone).date().isoformat()] += energy_step(a, b, (tb - ta).total_seconds() / 3600)
        return [{"date": d, "kwh": round(per_day.get(d, 0.0), 4)} for d in _day_keys(days, tz)]

    async def close(self) -> None:
        return None


class TimescaleStore:
    def __init__(self, pool) -> None:
        self._pool = pool

    @classmethod
    async def connect(cls, dsn: str) -> "TimescaleStore":
        import asyncpg

        pool = await asyncpg.create_pool(dsn, min_size=1, max_size=5, command_timeout=COMMAND_TIMEOUT)
        async with pool.acquire() as con:
            await con.execute(SCHEMA)
        return cls(pool)

    @asynccontextmanager
    async def _conn(self):
        """A pooled connection, failing with StoreUnavailable instead of waiting forever for a down database."""
        try:
            async with self._pool.acquire(timeout=ACQUIRE_TIMEOUT) as con:
                yield con
        except (TimeoutError, OSError) as ex:
            raise StoreUnavailable(str(ex) or type(ex).__name__) from ex

    async def write(self, rows: Sequence[StateRow]) -> None:
        if not rows:
            return
        async with self._conn() as con:
            # COPY is an order of magnitude faster than INSERT for batches.
            await con.copy_records_to_table(
                "state_history",
                records=[(r.time, r.device_id, r.capability, r.value_num, r.value_text) for r in rows],
                columns=["time", "device_id", "capability", "value_num", "value_text"],
            )

    async def history(self, device_id: str, capability: str, since: datetime, bucket_seconds: int | None) -> list[dict]:
        async with self._conn() as con:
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

    # The readings of one counter from $3 on, plus the last one before $3, each with the step from its predecessor
    # (same rules as energy_step: a drop below half is a reset worth the new value, a smaller drop counts
    # nothing, an implausible step counts nothing).
    _STEPS_SQL = """
        WITH pts AS (
            (SELECT time, value_num FROM state_history
              WHERE device_id = $1 AND capability = $2 AND value_num IS NOT NULL AND time < $3
              ORDER BY time DESC LIMIT 1)
            UNION ALL
            (SELECT time, value_num FROM state_history
              WHERE device_id = $1 AND capability = $2 AND value_num IS NOT NULL AND time >= $3)
        ), pairs AS (
            SELECT time, value_num AS b,
                   lag(value_num) OVER (ORDER BY time) AS a,
                   (extract(epoch FROM time - lag(time) OVER (ORDER BY time)) / 3600.0)::float8 AS hours
            FROM pts
        ), steps AS (
            SELECT time, CASE WHEN b >= a THEN b - a WHEN b < $5::float8 * a THEN b ELSE 0 END AS delta, hours FROM pairs
        )
        SELECT time, CASE WHEN delta IS NULL OR delta > $4::float8 * greatest(hours, 0) THEN 0 ELSE delta END AS kwh
        FROM steps WHERE time >= $3"""

    async def energy_kwh(self, device_id: str, capability: str, since: datetime) -> float | None:
        async with self._conn() as con:
            v = await con.fetchval(
                f"SELECT CASE WHEN count(*) = 0 THEN NULL ELSE coalesce(sum(kwh), 0) END FROM ({self._STEPS_SQL}) s",
                device_id, capability, since, MAX_KW, RESET_FRACTION,
            )
            return float(v) if v is not None else None

    async def energy_daily(self, device_id: str, capability: str, days: int, tz: str) -> list[dict]:
        async with self._conn() as con:
            # Each step is attributed to the local day of the later reading.
            recs = await con.fetch(
                f"""SELECT to_char(time AT TIME ZONE $6::text, 'YYYY-MM-DD') AS d, sum(kwh) AS kwh
                    FROM ({self._STEPS_SQL}) s GROUP BY d""",
                device_id, capability, _window_start(days, tz), MAX_KW, RESET_FRACTION, tz,
            )
        by_day = {r["d"]: float(r["kwh"] or 0) for r in recs}
        return [{"date": d, "kwh": round(by_day.get(d, 0.0), 4)} for d in _day_keys(days, tz)]

    async def close(self) -> None:
        await self._pool.close()
