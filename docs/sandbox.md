# Device sandbox

A separate app (port 8070) that simulates a whole house of devices so the hub can be developed and
tested without hardware. Every virtual device speaks its firmware's real protocol to the hub's real
MQTT broker, so the hub cannot tell it from a physical board.

```bash
docker compose --profile sandbox up -d --build     # hub on :8080, sandbox on :8070
```

Run without Docker (broker, core and analytics running locally):

```bash
dotnet run --project src/HomeAutomation.Sandbox          # API + world on :8070
(cd sandbox-ui && npm ci && npm run dev)                 # UI on :5174, proxied to :8070
```

## What is simulated

| Layer | How |
|---|---|
| Boards | ESP32 DevKit, ESP32-S3 N16R8, ESP32-C6 N8, Wemos D1 mini (ESP8266), Raspberry Pi Zero 2 W / 4, Sonoff Basic R2 / POW R2 / Dual R2 / B05. Real pin maps: flash pins, input-only pins, ADC1/ADC2, strapping pins, USB/UART pins, on-board LEDs. |
| Parts | DHT22, SHT40, BME280, DS18B20, BH1750, HC-SR501, AM312, LD2410, MC-38 reed, capacitive soil probe, WS2812B, relay, HLW8012, push button, Wi-Fi signal, uptime. Each reading has the datasheet's accuracy (a fixed per-part bias plus noise), resolution, response lag, minimum read interval, warm-up and failure rate (DHT22 reads fail now and then). |
| Wiring checks | Pin conflicts, flash pins, outputs on input-only pins, ADC2 with Wi-Fi, I2C address clashes, strapping/USB/UART pin warnings, 5 V parts, WS2812B level shifting, Pi without ADC, firmware/board mismatch. Errors are also printed in the boot log. |
| Power | Board idle draw, Wi-Fi bursts, relay coils and live LED-strip current (60 mA per LED at full white). Drawing more than the supply triggers a brownout reset with `rst:0xf (BROWNOUT_RST)`. |
| Firmware | ESPHome (MQTT discovery, ESPHome topics and log format), Tasmota 14 (native discovery, `cmnd/stat/tele` topics), HAS Pi agent (MQTT discovery, journald-style logs). The builder generates the matching ESPHome YAML, Tasmota console commands or Pi agent config. |
| Life cycle | Power, boot (ROM/bootloader lines), Improv onboarding for boards with no credentials, Wi-Fi scan and join (no AP / wrong password / weak signal), DHCP lease, mDNS announce, MQTT connect with last will, discovery, telemetry, reconnects. |
| Network | Virtual router (SSID, password, power), DHCP leases, mDNS table, faults: broker unreachable, flaky signal, interference. Signal strength comes from the room and the board's antenna. |
| House | Rooms on a floor plan with Wi-Fi signal, insulation and daylight. Outdoor temperature follows a South African summer day; rooms follow it through their insulation, people and heaters. Humidity, daylight plus lamps (lux), soil moisture (dries in sun, irrigation pump wets it), pressure, mains voltage (evening sag). People walk between rooms, sleep at night and trip PIRs; mmWave sees them sitting still. A 150 L / 3 kW geyser heats on its relay, its thermostat cuts out at 60 °C, and morning and evening showers draw it down. |
| Hub checks | The sandbox polls the hub's `/api/devices` and the analytics `/history` API to show, per device, whether the engine discovered it, whether it's online, and how many points are stored. |

Simulated time runs at 1x to 600x (default 60x: an hour per minute); sensor publishing stays in real time.

## API

`GET /api/world`, `GET /api/catalog`, `POST /api/design/check`, `POST/PATCH/DELETE /api/devices[/{id}]`,
`POST /api/devices/{id}/actions/{power-on|power-off|reboot|button|contact|shower|provision|factory-reset}`,
`GET /api/devices/{id}/serial`, `GET /api/devices/{id}/firmware`, `PUT /api/network`, `PUT /api/sim`,
`POST/PATCH/DELETE /api/rooms[/{id}]`, `POST /api/rooms/{id}/walk`, `POST /api/reset`, WebSocket `/ws`
(world snapshot twice a second plus every serial line and MQTT packet).

The world is saved to `/data/world.json` (volume `sandbox-data`).

## Next

Run real ESPHome firmware compiled for ESPHome's `host` platform as a virtual ESP32 next to the
simulated ones (Tasmota has no host build, so Sonoffs stay simulated).
