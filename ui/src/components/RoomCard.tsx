import { chipReading, deviceIcon, glowColor, primaryToggle, staleHint } from '../lib/devices'
import { formatDecimal, formatPower, plural } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, effectiveValue, isPending } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { climateOf, onCount, powerOf } from '../lib/rooms'
import type { DeviceSnapshot, StateValue } from '../lib/types'
import { Switch } from './Controls'

interface Props {
  home: HomeState
  name: string
  icon: string
  devices: DeviceSnapshot[]
  selected?: boolean
  outdoor?: boolean
  /** Extra content under the chips (e.g. the "place in suggested rooms" action). */
  footerAction?: React.ReactNode
  onSelect?: () => void
  onOpen: (id: string) => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

/** One room on the house grid: name, climate, device chips and a one-line summary. */
export function RoomCard({ home, name, icon, devices, selected, outdoor, footerAction, onSelect, onOpen, onCommand }: Props) {
  const climate = climateOf(devices)
  const on = onCount(home, devices)
  const power = powerOf(devices)
  const big = devices.length >= 4
  const climateText = [
    climate.temperature !== undefined ? `${formatDecimal(climate.temperature, 1, 1)}°` : null,
    climate.humidity !== undefined ? `${Math.round(climate.humidity)}%` : null,
  ]
    .filter(Boolean)
    .join(' · ')
  const summary = [
    devices.length === 0 ? 'No devices yet' : on > 0 ? `${on} on` : primaryCount(devices) > 0 ? 'All off' : plural(devices.length, 'device'),
    power > 0 ? formatPower(power) : null,
  ]
    .filter(Boolean)
    .join(' · ')
  const lightGlow = devices.some((d) => glowColor(home, d))

  return (
    <section
      className={`room-card${big ? ' big' : ''}${selected ? ' selected' : ''}${outdoor ? ' outdoor' : ''}${lightGlow ? ' lit' : ''}`}
      aria-label={name}
      aria-current={selected || undefined}
    >
      {onSelect && <button type="button" className="room-select" onClick={onSelect} aria-label={`Show ${name}`} />}
      <header className="room-card-head">
        <span className="room-card-name">
          <Icon name={icon} size={16} />
          {name}
        </span>
        {climateText && <span className="room-card-climate">{climateText}</span>}
      </header>
      <div className="chips">
        {devices.map((d) => (
          <DeviceChip key={d.descriptor.id} home={home} device={d} onOpen={onOpen} onCommand={onCommand} />
        ))}
      </div>
      <footer className="room-card-foot">
        <span>{summary}</span>
        {climate.lux !== undefined && <span title="Light level">Light {Math.round(climate.lux)} lx</span>}
        {footerAction}
      </footer>
    </section>
  )
}

function primaryCount(devices: DeviceSnapshot[]) {
  return devices.filter((d) => primaryToggle(d)).length
}

export function DeviceChip({ home, device, onOpen, onCommand }: Pick<Props, 'home' | 'onOpen' | 'onCommand'> & { device: DeviceSnapshot }) {
  const id = device.descriptor.id
  const name = displayName(home, id)
  const toggle = primaryToggle(device)
  const on = toggle ? effectiveValue(home, id, toggle.id) === true : false
  const glow = glowColor(home, device) ?? (on ? 'var(--accent)' : undefined)
  const reading = chipReading(home, device)
  return (
    <span className={`chip-d${on ? ' on' : ''}${device.online ? '' : ' offline'}`} style={glow ? { ['--led' as string]: glow } : undefined}>
      <button type="button" className="chip-open" onClick={() => onOpen(id)} aria-label={`Open ${name}`} title={name}>
        <Icon name={deviceIcon(device, home.config.devices[id]?.icon)} size={14} />
        <span className="chip-name">{name}</span>
        {reading && <span className="chip-value">{reading}</span>}
        <i
          className={`dot${!device.online ? ' down' : staleHint(device) ? ' stale' : ''}`}
          aria-label={!device.online ? 'Offline' : (staleHint(device) ?? 'Online')}
          title={staleHint(device)}
        />
      </button>
      {toggle && (
        <Switch
          small
          checked={on}
          label={`${name} power`}
          disabled={!device.online}
          pending={isPending(home, id, toggle.id)}
          onChange={(v) => onCommand(id, toggle.id, v)}
        />
      )}
    </span>
  )
}
