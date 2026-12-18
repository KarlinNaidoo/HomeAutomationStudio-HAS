# Home Automation Studio (HAS)

A local-first home automation platform built to be **fast** and **reliable**: devices are
discovered automatically, commands reach them in milliseconds, and every part of the system
recovers on its own from restarts and network drops.

| | |
|---|---|
| Core engine + gateway | C# / .NET 10 (ASP.NET Core, MQTTnet) |
| Device protocols | MQTT: ESPHome (MQTT discovery), Tasmota (native discovery) |
| Internal event bus | in-process lock-free bus, mirrored to NATS for other services |
| History & analytics | Python (FastAPI) + TimescaleDB |
| UI | React + TypeScript over WebSocket: glass design, light/dark, rooms, live charts, energy in rands, visual automation editor |
| Deployment | Docker Compose (Podman-compatible) |

## Quick start (no hardware needed)

Requires Docker Desktop (Windows/macOS) or Docker/Podman (Linux).

```bash
docker compose --profile sim up -d --build
```

Open **http://localhost:8080**. Six simulated devices appear: an ESPHome LED strip, an ESPHome
sensor node, a Sonoff Basic, a Sonoff POW (geyser with energy monitoring), a Sonoff Dual and a
Sonoff RGB bulb. They behave like the real firmware over a real MQTT broker.

New devices show up in a **new devices** tray on the Home page: pick a room and press Add.
Click any tile for its detail panel (controls, readings, history chart with 1h/6h/24h/7d ranges).
Set your electricity tariff (R/kWh) under Settings to get costs on the Energy page.

Drop `--profile sim` once you have real devices. See [docs/getting-started.md](docs/getting-started.md).

## Repository layout

```
src/
  HomeAutomation.Core            device model, adapter contract, event bus, engine, automations
  HomeAutomation.Adapters.Mqtt   self-healing MQTT connection, ESPHome/MQTT-discovery and Tasmota adapters
  HomeAutomation.Gateway         HTTP API, WebSocket live feed, NATS bridge, hosts the UI
  HomeAutomation.Simulator(.Cli) virtual ESPHome and Sonoff/Tasmota devices
tests/HomeAutomation.Tests       unit, end-to-end (real broker + simulated firmware), scale and API tests
ui/                              React + TypeScript web app
analytics/                       Python history/energy service (NATS -> TimescaleDB)
firmware/                        ESPHome configs and Tasmota setup notes
docker/, docker-compose.yml      container images and the full stack
scripts/smoke-test.sh            end-to-end check of the running stack, including restart recovery
docs/                            architecture, adapter contract, getting started
```

## Testing

```bash
dotnet test                                   # 83 tests: unit, end-to-end with simulated devices, scale, API
(cd ui && npm ci && npm test)                 # UI state and components
(cd analytics && pip install -e .[test] && pytest)
docker compose --profile sim up -d --build && scripts/smoke-test.sh   # whole stack, incl. broker/core/NATS restarts
```

The .NET tests run their own in-process MQTT broker, so they need no Docker. CI runs all of the
above on every push (`.github/workflows/ci.yml`).

## API

| Method | Path | |
|---|---|---|
| GET | `/api/health` | engine, MQTT and per-adapter health (503 when degraded) |
| GET | `/api/devices` | all devices with capabilities, state and availability |
| GET | `/api/devices/{id}` | one device |
| POST | `/api/devices/{id}/commands` | `{"capability":"led_strip:color_rgb","value":"#ff6600"}` |
| GET/PUT/DELETE | `/api/automations[/{id}]` | automation rules (stored in `data/automations.json`) |
| GET | `/api/home` | rooms, device names/rooms/favourites, settings (stored in `data/home.json`) |
| PUT | `/api/home/settings` | `{"homeName","tariffPerKwh","currency","timeZone"}` |
| PUT/DELETE | `/api/rooms/{id}` | `{"name":"Kitchen","icon":"chef"}`; deleting unassigns its devices |
| PATCH | `/api/devices/{id}` | any of `name`, `roomId` (`""` clears), `icon`, `adopted`, `favourite`, `componentNames` |
| GET | `/api/history/{device}/{capability}?hours=24&bucket=300` | history, proxied from analytics (503 if it isn't running) |
| GET | `/api/energy/summary?days=7` | live power, kWh per local day per meter, today's cost |
| WS | `/ws` | snapshot on connect, then every event live |
| GET | `:8090/history/{device}/{capability}?hours=24&bucket=300` | history from TimescaleDB |
| GET | `:8090/energy/{device}?hours=24` | kWh used (from a Tasmota energy counter) |
| GET | `:8090/energy/{device}/daily?days=7&tz=Africa/Johannesburg` | kWh per local calendar day |
