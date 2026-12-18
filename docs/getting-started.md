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
`conditions` must all hold, actions can have `delayMs`, rules can have a `cooldownMs`.

## Running without Docker (development)

```bash
# terminal 1: a broker (any MQTT broker on 1883), e.g. docker run -p 1883:1883 eclipse-mosquitto:2 mosquitto -c /mosquitto-no-auth.conf
dotnet run --project src/HomeAutomation.Gateway          # http://localhost:8080
dotnet run --project src/HomeAutomation.Simulator.Cli    # virtual devices
cd ui && npm ci && npm run dev                           # http://localhost:5173 with hot reload
```
