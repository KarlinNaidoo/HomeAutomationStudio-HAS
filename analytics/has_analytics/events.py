"""Turns hub events (as published on NATS by the gateway) into time-series rows."""

from __future__ import annotations

import json
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Any


@dataclass(frozen=True, slots=True)
class StateRow:
    time: datetime
    device_id: str
    capability: str
    value_num: float | None
    value_text: str | None


def parse_time(raw: str | None) -> datetime:
    if not raw:
        return datetime.now(timezone.utc)
    # .NET emits up to 7 fractional digits; Python accepts at most 6.
    if "." in raw:
        head, frac = raw.split(".", 1)
        digits = "".join(ch for ch in frac if ch.isdigit())
        tz = frac[len(digits):]
        raw = f"{head}.{digits[:6]}{tz}"
    dt = datetime.fromisoformat(raw.replace("Z", "+00:00"))
    return dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)


def _to_columns(value: Any) -> tuple[float | None, str | None]:
    if isinstance(value, bool):
        return (1.0 if value else 0.0), None
    if isinstance(value, (int, float)):
        return float(value), None
    if value is None:
        return None, None
    return None, str(value)


def rows_from_event(payload: bytes | str) -> list[StateRow]:
    """Returns rows for state and availability events; other events yield nothing."""
    try:
        evt = json.loads(payload)
    except (ValueError, UnicodeDecodeError):
        return []
    if not isinstance(evt, dict):
        return []
    kind = evt.get("type")
    device = evt.get("deviceId")
    if not isinstance(device, str):
        return []
    ts = parse_time(evt.get("timestamp"))
    if kind == "state_changed" and isinstance(evt.get("changes"), dict):
        rows = []
        for cap, value in evt["changes"].items():
            num, text = _to_columns(value)
            rows.append(StateRow(ts, device, cap, num, text))
        return rows
    if kind == "availability_changed":
        # A stale flag toggling (device quiet for a while, then heard again) is not an online/offline change:
        # it must not show up as availability history.
        if evt.get("onlineChanged") is False:
            return []
        num, _ = _to_columns(bool(evt.get("online")))
        return [StateRow(ts, device, "_online", num, None)]
    return []
