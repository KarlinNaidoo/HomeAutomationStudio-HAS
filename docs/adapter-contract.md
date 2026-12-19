# Adapter contract

Every protocol or ecosystem is supported by an adapter implementing
`HomeAutomation.Core.Adapters.IDeviceAdapter`:

| Duty | How |
|---|---|
| Discover devices | call `context.DeviceDiscoveredAsync(descriptor)`; call again when the device changes, `DeviceRemovedAsync` when it goes away |
| Describe capabilities | `DeviceDescriptor.Capabilities`, using the kinds in `CapabilityKinds` |
| Publish state | `context.StateChangedAsync(deviceId, changes)`; send only what you know, the engine drops duplicates |
| Report availability | `context.AvailabilityChangedAsync(deviceId, online)`, only from a real availability signal (LWT) |
| Flag silence (optional) | `context.StaleChangedAsync(deviceId, stale)`: advisory, the device stays online and accepts commands |
| Forget (optional) | `ForgetAsync(deviceId, ct)`: drop what you know so the device's next message announces it again |
| Accept commands | `ExecuteAsync(command, descriptor, ct)`: values are already validated and normalised (bool, double 0–100, `RgbColor`, string) |
| Report health | `GetHealth()` |

Rules:

- Device ids are `"<adapterId>:<stable id>"` (MAC address or hardware id, never an IP).
- Never block: return from `StartAsync` quickly and do long work on your own tasks.
- Honour the cancellation token in `ExecuteAsync`; the engine gives up after 5 s anyway.
- Do not apply commands optimistically: publish state when the device confirms it.
- Exceptions are caught and logged by the engine, but should be rare; malformed device data must
  be ignored, not thrown.

Register the adapter in `EngineHostedService`. A test with a simulated device in
`tests/HomeAutomation.Tests/Integration` is expected for every adapter.
