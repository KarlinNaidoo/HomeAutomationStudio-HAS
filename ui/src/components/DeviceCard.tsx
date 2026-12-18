import { groupByComponent } from '../lib/homeState'
import type { DeviceSnapshot, StateValue } from '../lib/types'
import { CapabilityControl } from './CapabilityControl'

interface Props {
  device: DeviceSnapshot
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

export function DeviceCard({ device, onCommand }: Props) {
  const d = device.descriptor
  const groups = groupByComponent(d.capabilities)
  return (
    <article className={`card ${device.online ? '' : 'offline'}`} aria-label={d.name}>
      <header>
        <div>
          <h3>{d.name}</h3>
          <p className="muted">
            {[d.model, d.adapterId === 'tasmota' ? 'Tasmota' : d.adapterId === 'mqtt' ? 'ESPHome / MQTT' : d.adapterId]
              .filter(Boolean)
              .join(' · ')}
          </p>
        </div>
        <span className={`dot ${device.online ? 'up' : 'down'}`} title={device.online ? 'Online' : 'Offline'}>
          {device.online ? 'Online' : 'Offline'}
        </span>
      </header>
      {groups.map(([component, caps]) => {
        const power = caps.find((c) => c.kind === 'on_off')
        const rest = caps.filter((c) => c !== power)
        return (
          <section key={component} className="component">
            <div className="row">
              <strong>{d.metadata[`name.${component}`] ?? prettify(component)}</strong>
              {power ? (
                <CapabilityControl
                  capability={power}
                  value={device.state[power.id]}
                  disabled={!device.online}
                  onChange={(v) => onCommand(d.id, power.id, v)}
                />
              ) : rest.length === 1 && (rest[0].kind === 'measurement' || rest[0].kind === 'binary_state') ? (
                <CapabilityControl capability={rest[0]} value={device.state[rest[0].id]} disabled onChange={() => {}} />
              ) : null}
            </div>
            {!(power === undefined && rest.length === 1 && (rest[0].kind === 'measurement' || rest[0].kind === 'binary_state')) &&
              rest.map((c) => (
                <CapabilityControl
                  key={c.id}
                  capability={c}
                  value={device.state[c.id]}
                  disabled={!device.online}
                  onChange={(v) => onCommand(d.id, c.id, v)}
                />
              ))}
          </section>
        )
      })}
    </article>
  )
}

export function prettify(component: string) {
  const s = component.replace(/[_-]+/g, ' ').trim()
  return s.charAt(0).toUpperCase() + s.slice(1)
}
