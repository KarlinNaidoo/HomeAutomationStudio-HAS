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
