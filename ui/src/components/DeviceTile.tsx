import { deviceIcon, deviceSummary, glowColor, primaryToggle, protocolLabel, staleHint } from '../lib/devices'
import type { HomeState } from '../lib/homeState'
import { displayName, effectiveValue, isPending } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { DeviceSnapshot, StateValue } from '../lib/types'
import { Switch } from './Controls'

interface Props {
  home: HomeState
  device: DeviceSnapshot
  onOpen: (id: string) => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

export function DeviceTile({ home, device, onOpen, onCommand }: Props) {
  const id = device.descriptor.id
  const name = displayName(home, id)
  const toggle = primaryToggle(device)
  const on = toggle ? effectiveValue(home, id, toggle.id) === true : false
  const glow = glowColor(home, device)
  const meta = home.config.devices[id]
  return (
    <article
      className={`tile glass${on ? ' active' : ''}${device.online ? '' : ' offline'}`}
      style={glow ? { ['--glow' as string]: glow } : undefined}
      aria-label={name}
    >
      <button type="button" className="tile-open" onClick={() => onOpen(id)} aria-label={`Open ${name}`} />
      <div className="tile-top">
        <span className="tile-icon">
          <Icon name={deviceIcon(device, meta?.icon)} size={22} />
        </span>
        {toggle && (
          <Switch
            checked={on}
            label={`${name} power`}
            disabled={!device.online}
            pending={isPending(home, id, toggle.id)}
            onChange={(v) => onCommand(id, toggle.id, v)}
          />
        )}
      </div>
      <div className="tile-body">
        <h3>{name}</h3>
        <p className="tile-status">{deviceSummary(home, device)}</p>
        {staleHint(device) && <small className="stale-hint">{staleHint(device)}</small>}
      </div>
      <span className="tile-proto">
        {!device.online && <i className="dot down" />}
        {protocolLabel(device.descriptor)}
      </span>
    </article>
  )
}
