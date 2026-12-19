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
| UI | React + TypeScript over WebSocket |
| Deployment | Docker Compose (Podman-compatible) |

## Quick start (no hardware needed)

Requires Docker Desktop (Windows/macOS) or Docker/Podman (Linux).

```bash
docker compose --profile sim up -d --build
```

Open **http://localhost:8080**. Six simulated devices appear: an ESPHome LED strip, an ESPHome
sensor node, a Sonoff Basic, a Sonoff POW (geyser with energy monitoring), a Sonoff Dual and a
Sonoff RGB bulb. They behave like the real firmware over a real MQTT broker.

Drop `--profile sim` once you have real devices. See [docs/getting-started.md](docs/getting-started.md).

### Device sandbox

```bash
docker compose --profile sandbox up -d --build
```

Open **http://localhost:8070** for a virtual house: build devices from real boards (ESP32, ESP32-S3,
ESP32-C6, ESP8266, Raspberry Pi, Sonoffs) and parts (DHT22, SHT40, BME280, DS18B20, BH1750, PIRs,
mmWave, reed switches, WS2812B strips, relays, power meters), then watch each one boot, onboard over
Improv, join Wi-Fi, get an IP, announce on mDNS, connect to MQTT and get discovered by the hub at
:8080, with its data stored in TimescaleDB. See [docs/sandbox.md](docs/sandbox.md).
Use either `sim` or `sandbox`, not both: the smoke test expects exactly the six `sim` devices.

## Repository layout

```
src/
  HomeAutomation.Core            device model, adapter contract, event bus, engine, automations
  HomeAutomation.Adapters.Mqtt   self-healing MQTT connection, ESPHome/MQTT-discovery and Tasmota adapters
  HomeAutomation.Gateway         HTTP API, WebSocket live feed, NATS bridge, hosts the UI
  HomeAutomation.Simulator(.Cli) virtual ESPHome and Sonoff/Tasmota devices
  HomeAutomation.Sandbox         device sandbox: parts library, house physics, device life cycle, API
tests/HomeAutomation.Tests       unit, end-to-end (real broker + simulated firmware), scale and API tests
ui/                              React + TypeScript web app
sandbox-ui/                      React + TypeScript UI of the device sandbox
analytics/                       Python history/energy service (NATS -> TimescaleDB)
firmware/                        ESPHome configs and Tasmota setup notes
docker/, docker-compose.yml      container images and the full stack
scripts/smoke-test.sh            end-to-end check of the running stack, including restart recovery
docs/                            architecture, adapter contract, getting started
```

## Testing

```bash
dotnet test                                   # 105 tests: unit, end-to-end with simulated devices, sandbox, scale, API
(cd ui && npm ci && npm test)                 # UI state and components
(cd sandbox-ui && npm ci && npm test)         # sandbox UI logic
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
| WS | `/ws` | snapshot on connect, then every event live |
| GET | `:8090/history/{device}/{capability}?hours=24&bucket=300` | history from TimescaleDB |
| GET | `:8090/energy/{device}?hours=24` | kWh used (from a Tasmota energy counter) |
