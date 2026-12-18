# Architecture

```
 ESPHome / Tasmota devices
          │  MQTT (discovery + state + commands)
          ▼
   ┌───────────────┐      ┌────────────────────────── core process (.NET) ──────────────────────────┐
   │   Mosquitto   │◄────►│ MqttConnection ─► adapters ─► DeviceRegistry ─► InMemoryEventBus ─┬─► WebSocket ─► UI
   └───────────────┘      │  (self-healing)   (mqtt,      (state, dedupe)    (per-subscriber  ├─► AutomationEngine ─► HomeEngine.ExecuteAsync
                          │                    tasmota)                        bounded queues) └─► NatsBridge
                          └───────────────────────────────────────────────────────────────────────┬─┘
                                                                                                  ▼
                                                                         NATS ─► analytics (Python) ─► TimescaleDB
```

## Why it is fast

- **One hop for control.** UI/automation → engine → adapter → MQTT → device. No database, no
  inter-service RPC on the control path. Measured by the test suite (4-core VM, local broker,
  simulated devices): command → device → confirmed state p50 3.9 ms / p95 7.2 ms; motion sensor →
  two lights on in 3.7 ms; 200 devices discovered in 1.2 s; ~5,000 state updates/s. Real Wi-Fi
  devices add their own radio latency (typically 5–30 ms).
- **Event-driven automations** indexed by trigger device: a state change evaluates only the rules
  that can care about it.
- **State de-duplication:** repeated identical reports never reach the bus, UI or database.
- **Batch writes** to TimescaleDB with `COPY`; history never slows control.

## Why it is reliable

- **Isolation:** each event-bus subscriber has its own bounded queue; a slow or crashing consumer
  (a stuck browser tab, the database) cannot block devices or automations. Adapters that throw,
  hang or fail to start are contained, time-boxed (5 s) and reported in `/api/health`.
- **Self-healing connections:** MQTT reconnects with back-off and re-subscribes; NATS reconnects
  forever; the analytics writer buffers rows (bounded) while the database is down.
- **State is rebuilt from the devices:** discovery configs and states are retained on the broker,
  so a core restart is back to full state within a second. Verified by `scripts/smoke-test.sh`.
- **Availability tracking** through MQTT last-will: a powered-off device shows offline at once and
  commands to it fail fast instead of hanging.
- **Atomic config writes** (temp file + rename) so a power cut cannot corrupt automations.

## Device model

A device has **capabilities**, each identified as `component:kind`, e.g. `led_strip:brightness`,
`relay2:on_off`, `energy_power:measurement`. Kinds: `on_off`, `brightness` (0–100 %),
`color_rgb` (`#rrggbb`), `color_temp` (mireds), `effect`, `measurement`, `binary_state`.
The UI, automations and analytics only know capabilities, never protocols.

See [adapter-contract.md](adapter-contract.md) for writing a new adapter.

## Roadmap

- Milestone 2: mDNS discovery + ESPHome native API adapter, Sonoff eWeLink LAN (DIY) adapter,
  per-device history charts in the UI, authentication for the UI/API.
- Milestone 3: Matter (via python-matter-server), Zigbee (Zigbee2MQTT is already compatible with the
  MQTT discovery adapter), cameras via go2rtc/Frigate media service.
- Out-of-process adapter plug-ins (separate containers speaking the same contract over NATS).
