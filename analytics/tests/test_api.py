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
    assert [d["kwh"] for d in r] == [0.0, 2.0, 0.5]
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


async def test_energy_hours_is_bounded(client):
    assert (await client.get("/energy/x", params={"hours": 24 * 367})).status_code == 422
