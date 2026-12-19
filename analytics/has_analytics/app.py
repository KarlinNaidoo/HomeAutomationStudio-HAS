"""HTTP API + NATS consumer."""

from __future__ import annotations

import logging
import os
from contextlib import asynccontextmanager
from datetime import datetime, timedelta, timezone

from fastapi import FastAPI, HTTPException, Query

from .events import rows_from_event
from .store import MemoryStore, Store, TimescaleStore
from .writer import BatchWriter

log = logging.getLogger("has_analytics")


def create_app(store: Store | None = None, nats_url: str | None = None, subject_prefix: str = "has") -> FastAPI:
    state: dict = {}

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        s = store
        if s is None:
            dsn = os.environ.get("DATABASE_URL")
            s = await TimescaleStore.connect(dsn) if dsn else MemoryStore()
        writer = BatchWriter(s)
        writer.start()
        state.update(store=s, writer=writer, nats=None, received=0)

        url = nats_url if nats_url is not None else os.environ.get("NATS_URL")
        if url:
            import nats

            async def on_msg(msg):
                state["received"] += 1
                writer.add(rows_from_event(msg.data))

            nc = await nats.connect(url, max_reconnect_attempts=-1, name="has-analytics")
            await nc.subscribe(f"{subject_prefix}.events.state.>", cb=on_msg)
            await nc.subscribe(f"{subject_prefix}.events.availability.>", cb=on_msg)
            state["nats"] = nc
            log.info("Following hub events on %s", url)
        yield
        if state["nats"]:
            await state["nats"].drain()
        await writer.stop()
        await s.close()

    app = FastAPI(title="Home Automation Studio analytics", lifespan=lifespan)
    app.state.svc = state

    @app.get("/health")
    async def health():
        nc = state.get("nats")
        w: BatchWriter = state["writer"]
        return {
            "status": "healthy" if (nc is None or nc.is_connected) and w.failures == 0 else "degraded",
            "natsConnected": bool(nc and nc.is_connected),
            "eventsReceived": state["received"],
            "rowsWritten": w.written,
            "rowsPending": w.pending,
            "rowsDropped": w.dropped,
            "writeFailures": w.failures,
        }

    @app.get("/history/{device_id}/{capability}")
    async def history(
        device_id: str,
        capability: str,
        hours: float = Query(24, gt=0, le=24 * 366),
        bucket: int | None = Query(None, ge=1, description="Average into buckets of this many seconds"),
    ):
        await state["writer"].flush()
        since = datetime.now(timezone.utc) - timedelta(hours=hours)
        return {"deviceId": device_id, "capability": capability, "points": await state["store"].history(device_id, capability, since, bucket)}

    @app.get("/energy/{device_id}")
    async def energy(device_id: str, capability: str = "energy_total:measurement", hours: float = Query(24, gt=0, le=24 * 366)):
        await state["writer"].flush()
        since = datetime.now(timezone.utc) - timedelta(hours=hours)
        kwh = await state["store"].energy_kwh(device_id, capability, since)
        if kwh is None:
            raise HTTPException(404, "no energy data for this device")
        return {"deviceId": device_id, "hours": hours, "kwh": round(kwh, 4)}

    @app.get("/energy/{device_id}/daily")
    async def energy_daily(
        device_id: str,
        capability: str = "energy_total:measurement",
        days: int = Query(7, ge=1, le=366),
        tz: str = "Africa/Johannesburg",
    ):
        from zoneinfo import ZoneInfo, ZoneInfoNotFoundError

        try:
            ZoneInfo(tz)
        except (ZoneInfoNotFoundError, ValueError):
            raise HTTPException(400, "unknown time zone")
        await state["writer"].flush()
        return {"deviceId": device_id, "days": await state["store"].energy_daily(device_id, capability, days, tz)}

    return app


app = create_app()
