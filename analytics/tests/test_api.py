import asyncio
import json
from datetime import datetime, timedelta, timezone

import httpx
import pytest

from has_analytics.app import create_app
from has_analytics.events import rows_from_event
from has_analytics.store import MemoryStore


@pytest.fixture
async def client():
    store = MemoryStore()
    app = create_app(store=store, nats_url="")
    async with app.router.lifespan_context(app):
        transport = httpx.ASGITransport(app=app)
        async with httpx.AsyncClient(transport=transport, base_url="http://t") as c:
            c.app = app  # type: ignore[attr-defined]
            yield c


def feed(client, evt):
    client.app.state.svc["writer"].add(rows_from_event(json.dumps(evt)))


async def test_health(client):
    r = await client.get("/health")
    assert r.status_code == 200
    assert r.json()["status"] == "healthy"


async def test_history_raw_and_bucketed(client):
    now = datetime.now(timezone.utc)
    for i, temp in enumerate([20.0, 22.0, 24.0]):
        feed(client, {"type": "state_changed", "deviceId": "mqtt:hall", "changes": {"temperature:measurement": temp},
                      "timestamp": (now - timedelta(minutes=3 - i)).isoformat()})
    raw = (await client.get("/history/mqtt:hall/temperature:measurement")).json()
    assert [p["value"] for p in raw["points"]] == [20.0, 22.0, 24.0]
    bucketed = (await client.get("/history/mqtt:hall/temperature:measurement", params={"bucket": 3600})).json()["points"]
    assert len(bucketed) >= 1
    assert all(b["min"] <= b["value"] <= b["max"] for b in bucketed)


async def test_energy_from_total_counter(client):
    now = datetime.now(timezone.utc)
    for i, total in enumerate([12.0, 12.5, 15.25]):
        feed(client, {"type": "state_changed", "deviceId": "tasmota:geyser", "changes": {"energy_total:measurement": total},
                      "timestamp": (now - timedelta(hours=3 - i)).isoformat()})
    r = await client.get("/energy/tasmota:geyser")
    assert r.json()["kwh"] == 3.25
    assert (await client.get("/energy/nope")).status_code == 404


async def test_rejects_bad_query(client):
    assert (await client.get("/history/a/b", params={"hours": -1})).status_code == 422


async def test_energy_daily_buckets_by_local_day(client):
    from zoneinfo import ZoneInfo

    tz = ZoneInfo("Africa/Johannesburg")
    now = datetime.now(tz)
    start_today = now.replace(hour=0, minute=30, second=0, microsecond=0)
    yesterday = start_today - timedelta(days=1)
    for t, total in [(yesterday, 10.0), (yesterday + timedelta(hours=5), 12.0), (start_today, 12.5), (start_today + timedelta(minutes=10), 13.0)]:
        feed(client, {"type": "state_changed", "deviceId": "tasmota:geyser", "changes": {"energy_total:measurement": total}, "timestamp": t.isoformat()})
    r = (await client.get("/energy/tasmota:geyser/daily", params={"days": 3})).json()["days"]
    assert [d["date"] for d in r] == [(now.date() - timedelta(days=i)).isoformat() for i in (2, 1, 0)]
    # The step from yesterday's last reading (12.0) to today's first (12.5) belongs to today.
    assert [d["kwh"] for d in r] == [0.0, 2.0, 1.0]
    assert (await client.get("/energy/x/daily", params={"tz": "Mars/Base"})).status_code == 400


async def test_energy_survives_counter_reset(client):
    now = datetime.now(timezone.utc)
    # 100 -> 102 (+2), reset to 0, 0 -> 1.5 (+1.5)
    for i, total in enumerate([100.0, 102.0, 0.0, 1.5]):
        feed(client, {"type": "state_changed", "deviceId": "tasmota:plug", "changes": {"energy_total:measurement": total},
                      "timestamp": (now - timedelta(minutes=40 - i * 10)).isoformat()})
    assert (await client.get("/energy/tasmota:plug")).json()["kwh"] == 3.5
    days = (await client.get("/energy/tasmota:plug/daily", params={"days": 2, "tz": "UTC"})).json()["days"]
    assert sum(d["kwh"] for d in days) == 3.5


async def test_slightly_lower_total_after_power_loss_is_not_a_reset(client):
    now = datetime.now(timezone.utc)
    # 100 -> 101 (+1), Tasmota restores 100.8 after a power cut (0, not +100.8), 100.8 -> 101.3 (+0.5)
    for i, total in enumerate([100.0, 101.0, 100.8, 101.3]):
        feed(client, {"type": "state_changed", "deviceId": "tasmota:geyser", "changes": {"energy_total:measurement": total},
                      "timestamp": (now - timedelta(minutes=40 - i * 10)).isoformat()})
    assert (await client.get("/energy/tasmota:geyser")).json()["kwh"] == 1.5


async def test_energy_hours_is_bounded(client):
    assert (await client.get("/energy/x", params={"hours": 24 * 367})).status_code == 422


async def test_energy_counts_step_across_window_start_and_caps_glitches(client):
    now = datetime.now(timezone.utc)
    # 30 h ago: 50; 20 h ago: 51 (inside a 24 h window, the step from 50 counts); a glitch to 9999 an hour later
    # (implausible: >25 kW) and back to 52 (looks like a reset to 52 within 1 h: also implausible, so ignored).
    for hours_ago, total in [(30, 50.0), (20, 51.0), (19, 9999.0), (18, 52.0), (17, 52.5)]:
        feed(client, {"type": "state_changed", "deviceId": "tasmota:meter", "changes": {"energy_total:measurement": total},
                      "timestamp": (now - timedelta(hours=hours_ago)).isoformat()})
    assert (await client.get("/energy/tasmota:meter")).json()["kwh"] == 1.5


async def test_request_flush_times_out_when_database_hangs():
    class HangingStore(MemoryStore):
        hang = True

        async def write(self, rows):
            if self.hang:
                await asyncio.sleep(3600)
            await super().write(rows)

    store = HangingStore()
    app = create_app(store=store, nats_url="", api_flush_timeout=0.05)
    async with app.router.lifespan_context(app):
        writer = app.state.svc["writer"]
        writer.add(rows_from_event(json.dumps({"type": "state_changed", "deviceId": "d", "changes": {"t:measurement": 1.0}})))
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://t") as c:
            r = await asyncio.wait_for(c.get("/history/d/t:measurement"), timeout=2)
        assert r.status_code == 200
        assert writer.pending == 1  # the row taken out for the cancelled write went back into the buffer
        store.hang = False  # let shutdown's final flush through
