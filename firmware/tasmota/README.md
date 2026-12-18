# Sonoff devices with Tasmota

Home Automation Studio speaks Tasmota's native MQTT discovery, so a flashed Sonoff needs only
its MQTT settings. No templates or rules are needed on the hub.

## Flash

1. Sonoff Basic R2/R4, Mini, POW, Dual and B05 bulbs can be flashed over serial
   (3.3 V USB-UART adapter, hold the button while powering up) using
   [Tasmota Web Installer](https://tasmota.github.io/install/).
   Newer models (Basic R4, MINIR4, ESP32-based) work the same way.
2. Join the `tasmota-XXXX` Wi-Fi hotspot and enter your Wi-Fi details.

## Point it at the hub

In the Tasmota console (or Configuration -> MQTT):

```
Backlog MqttHost 192.168.1.10; MqttUser devices; MqttPassword choose-a-password; Topic sonoff_kitchen; SetOption19 0
```

- `SetOption19 0` keeps Tasmota's native discovery on (the default since Tasmota 9.2).
  The hub listens on `tasmota/discovery/#`.
- Give each device a unique `Topic`; it becomes part of its MQTT topics.
- For energy monitoring devices (POW), `TelePeriod 10` sends readings every 10 seconds.

The device appears in the hub within a second of connecting.

## Sonoff devices without flashing

- **eWeLink LAN / DIY mode** (stock firmware, local HTTP on port 8081): planned adapter, milestone 2.
- **Matter-certified Sonoff** (e.g. MINIR4M): planned Matter adapter.
