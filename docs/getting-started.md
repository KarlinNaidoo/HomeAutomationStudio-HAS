# Getting started

## 1. Run the hub (Windows PC for now)

1. Install [Docker Desktop](https://www.docker.com/products/docker-desktop/) (WSL 2 backend).
2. Clone this repository and in its folder run:
   ```powershell
   docker compose --profile sim up -d --build
   ```
3. Open http://localhost:8080. You should see six simulated devices; try the switches and colour picker.
4. Allow inbound TCP **1883** (MQTT) in Windows Firewall so real devices on your Wi-Fi can reach the broker.
   Find your PC's LAN IP with `ipconfig`; devices use it as their MQTT broker.

Set a database password before real use: create a `.env` file next to `docker-compose.yml` with
`HAS_DB_PASSWORD=something-long`.

When the dedicated hub (mini PC) arrives, install Docker or Podman on it and run the same command.

## 2. Secure the broker (before adding real devices)

```bash
docker compose exec mqtt mosquitto_passwd -c -b /mosquitto/data/passwd devices choose-a-password
```
Then in `docker/mosquitto/mosquitto.conf` set `allow_anonymous false` and add
`password_file /mosquitto/data/passwd`, and give the core service the same credentials
(`Gateway__Mqtt__Username` / `Gateway__Mqtt__Password` in `docker-compose.yml`). Restart with
`docker compose up -d`.

## 3. Add an ESPHome device (e.g. the LED strip)

1. `pip install esphome` (or use the ESPHome web dashboard).
2. Copy `firmware/esphome/secrets.example.yaml` to `secrets.yaml` and fill it in, with
   `mqtt_broker` set to the hub's IP.
3. `esphome run firmware/esphome/led-strip.yaml` (USB the first time, over the air afterwards).
   You can also give it Wi-Fi from a phone over Bluetooth (Improv BLE) or from the browser over USB.
4. It appears in the UI as soon as it connects.

## 4. Add a Sonoff

Flash Tasmota and point it at the broker: see [firmware/tasmota/README.md](../firmware/tasmota/README.md).

## 5. Automations

Use the Automations tab, or the API:

```bash
curl -X PUT localhost:8080/api/automations/hall-motion -H 'Content-Type: application/json' -d '{
  "id": "hall-motion", "name": "Hall light on motion",
  "trigger":   {"deviceId": "mqtt:c6c6c6000001", "capabilityId": "motion:binary_state", "equalTo": true},
  "conditions": [],
  "actions":   [{"deviceId": "mqtt:a0b1c2d3e4f5", "capabilityId": "led_strip:on_off", "value": true}]
}'
```

Triggers fire once when they start matching (not repeatedly). `above`/`below` work for numbers,
`conditions` must all hold, actions can have `delayMs` (up to 24 h), rules can have a `cooldownMs`. Delayed actions survive a restart; when a rule is edited or deleted, its pending "off" actions run at once and the others are dropped.
Action values are checked like commands (a brightness of `"banana"` or `500` is refused).

**Schedules.** A trigger can be a time of day instead of a device, in the home's time zone (Settings):

```json
"trigger": {"time": "04:00", "days": [1, 2, 3, 4, 5]}
```

`days` are 0 = Sunday .. 6 = Saturday (empty or missing = every day). Or relative to the sun, once
the home's `latitude`/`longitude` are set (`PUT /api/home/settings`):

```json
"trigger": {"sun": "sunset", "offsetMinutes": -30}
```

A schedule fires once in its minute. Times missed while the hub was off are not caught up, and the
minute in which the hub starts is skipped (so a restart never runs a rule twice). On the day clocks
change, a time that doesn't exist is skipped and a repeated one runs once.

`GET /api/automations` adds `lastRunAt` (since the hub started) and `missingDevices` (referenced
devices the hub doesn't know, e.g. forgotten ones) to each rule. A rule that refers to a missing
device can still be renamed or paused.

## 6. Reaching the hub by name (optional hardening)

The hub answers on any host name or IP by default, so it works from any device on your LAN. To
accept only the names you use (protects against DNS-rebinding attacks from web pages), set the
standard ASP.NET `AllowedHosts` list, semicolon-separated, e.g. in `docker-compose.yml`:

```yaml
environment:
  AllowedHosts: "hub.local;192.168.1.10;localhost"
```

Requests with any other `Host` header then get a 400.

## Running without Docker (development)

```bash
# terminal 1: a broker (any MQTT broker on 1883), e.g. docker run -p 1883:1883 eclipse-mosquitto:2 mosquitto -c /mosquitto-no-auth.conf
dotnet run --project src/HomeAutomation.Gateway          # http://localhost:8080
dotnet run --project src/HomeAutomation.Simulator.Cli    # virtual devices
cd ui && npm ci && npm run dev                           # http://localhost:5173 with hot reload
```
