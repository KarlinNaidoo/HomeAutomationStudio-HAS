import json
from datetime import timezone

from has_analytics.events import parse_time, rows_from_event


def test_state_changed_becomes_rows():
    evt = {
        "type": "state_changed",
        "deviceId": "tasmota:DC4F22D4E5F6",
        "changes": {"energy_power:measurement": 3000, "relay:on_off": True, "led:color_rgb": "#ff0000", "x": None},
        "timestamp": "2026-12-18T10:00:00.1234567+00:00",
    }
    rows = {r.capability: r for r in rows_from_event(json.dumps(evt))}
    assert rows["energy_power:measurement"].value_num == 3000.0
    assert rows["relay:on_off"].value_num == 1.0
    assert rows["led:color_rgb"].value_text == "#ff0000"
    assert rows["x"].value_num is None and rows["x"].value_text is None
    assert rows["relay:on_off"].time.microsecond == 123456


def test_availability_becomes_online_series():
    rows = rows_from_event(json.dumps({"type": "availability_changed", "deviceId": "d", "online": False, "timestamp": "2026-12-18T10:00:00Z"}))
    assert [(r.capability, r.value_num) for r in rows] == [("_online", 0.0)]


def test_stale_toggles_are_not_availability_history():
    base = {"type": "availability_changed", "deviceId": "d", "online": True, "timestamp": "2026-12-18T10:00:00Z"}
    assert rows_from_event(json.dumps({**base, "stale": True, "onlineChanged": False})) == []
    assert rows_from_event(json.dumps({**base, "stale": False, "onlineChanged": False})) == []
    assert len(rows_from_event(json.dumps({**base, "onlineChanged": True}))) == 1


def test_ignores_other_and_malformed_events():
    assert rows_from_event(b"not json") == []
    assert rows_from_event(b"[1,2]") == []
    assert rows_from_event(json.dumps({"type": "device_added", "device": {}})) == []
    assert rows_from_event(json.dumps({"type": "state_changed", "deviceId": 5, "changes": {}})) == []


def test_parse_time_defaults_to_utc():
    assert parse_time("2026-12-18T10:00:00").tzinfo == timezone.utc
    assert parse_time(None).tzinfo is not None
