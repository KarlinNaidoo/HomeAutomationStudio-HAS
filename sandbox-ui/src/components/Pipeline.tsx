import type { DeviceView, Stage } from '../lib/types'
import { fmtAmps, supplyKindLabel } from '../lib/format'

type StepState = 'done' | 'active' | 'failed' | 'pending' | 'skipped'

const INDEX: Record<Stage, number> = {
  Off: 0, Booting: 1, Provisioning: 2, WifiScanning: 3, WifiConnecting: 3, WifiFailed: 3,
  Dhcp: 4, Mdns: 5, MqttConnecting: 6, MqttFailed: 6, Online: 7,
}

export interface Step { key: string; label: string; state: StepState; detail?: string }

/** The device's path from power to stored data, as a list of steps with their state. */
export function pipelineSteps(d: DeviceView, hubReachable: boolean): Step[] {
  const idx = INDEX[d.stage]
  const failed = d.stage === 'WifiFailed' || d.stage === 'MqttFailed'
  const at = (i: number): StepState => (d.stage === 'Off' ? 'pending' : idx > i ? 'done' : idx === i ? (failed ? 'failed' : 'active') : 'pending')
  const fw = d.config.firmware
  const steps: Step[] = [
    { key: 'power', label: 'Power', state: d.stage === 'Off' ? 'failed' : 'done', detail: d.stage === 'Off' ? 'Unplugged' : d.circuit?.overload ? `Overloaded: ${d.circuit.overload}` : `${fmtAmps(d.currentMa / 1000)} from a ${d.config.supplyVolts ?? 5} V ${fmtAmps(d.config.supplyMa / 1000)} ${supplyKindLabel(d.config.supplyKind)}` },
    { key: 'boot', label: 'Boot', state: at(1), detail: d.boots > 0 ? `Boot #${d.boots}${d.brownouts ? `, ${d.brownouts} brownout${d.brownouts > 1 ? 's' : ''}` : ''}` : undefined },
    {
      key: 'onboard', label: fw === 'esphome' ? 'Improv onboarding' : fw === 'tasmota' ? 'Wi-Fi setup' : 'Imager setup',
      state: d.stage === 'Provisioning' ? 'active' : d.stage === 'Off' ? 'pending' : idx > 2 ? 'done' : 'pending',
      detail: d.stage === 'Provisioning' ? d.stageDetail ?? undefined : d.config.wifiSsid ? `Stored: ${d.config.wifiSsid}` : undefined,
    },
    { key: 'wifi', label: 'Join Wi-Fi', state: at(3), detail: idx === 3 ? d.stageDetail ?? undefined : idx > 3 ? `${d.rssi} dBm` : undefined },
    { key: 'dhcp', label: 'DHCP', state: at(4), detail: d.ip ?? undefined },
    { key: 'mdns', label: 'mDNS', state: fw === 'tasmota' ? (idx > 5 ? 'skipped' : 'pending') : at(5), detail: fw === 'tasmota' ? 'Off in Tasmota builds' : idx > 5 ? `${d.hostname}.local` : undefined },
    { key: 'mqtt', label: 'MQTT', state: at(6), detail: idx === 6 ? d.stageDetail ?? undefined : idx > 6 ? 'Connected, discovery published' : undefined },
  ]
  const hub = d.hub
  steps.push({
    key: 'hub', label: 'Hub discovered',
    state: !hubReachable ? 'pending' : hub?.discovered ? (hub.online ? 'done' : 'failed') : d.stage === 'Online' ? 'active' : 'pending',
    detail: !hubReachable ? 'Hub not reachable' : hub?.discovered ? `${hub.capabilities} capabilities · ${hub.online ? 'online' : 'marked offline'}` : undefined,
  })
  steps.push({
    key: 'stored', label: 'Data stored',
    state: hub?.storedPoints ? 'done' : hub?.discovered ? 'active' : 'pending',
    detail: hub?.storedPoints ? `${hub.storedPoints} points of ${hub.storedCapability} (24 h)` : undefined,
  })
  return steps
}

export function Pipeline({ device, hubReachable }: { device: DeviceView; hubReachable: boolean }) {
  const steps = pipelineSteps(device, hubReachable)
  return (
    <ol className="pipeline">
      {steps.map((s) => (
        <li key={s.key} className={`step ${s.state}`}>
          <span className="step-dot" aria-hidden>{s.state === 'done' ? '✓' : s.state === 'failed' ? '!' : s.state === 'skipped' ? '–' : ''}</span>
          <span className="step-label">{s.label}</span>
          {s.detail && <span className="step-detail muted small">{s.detail}</span>}
        </li>
      ))}
    </ol>
  )
}
