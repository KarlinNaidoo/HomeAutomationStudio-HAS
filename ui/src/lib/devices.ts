import { formatNumber, formatPower } from './format'
import type { HomeState } from './homeState'
import { effectiveValue, prettify } from './homeState'
import type { Capability, DeviceSnapshot, StateValue } from './types'

export type DeviceKind = 'light' | 'strip' | 'plug' | 'sensor' | 'motion' | 'meter' | 'switch'

export function deviceKind(d: DeviceSnapshot): DeviceKind {
  const caps = d.descriptor.capabilities
  const has = (k: string) => caps.some((c) => c.kind === k)
  const name = `${d.descriptor.name} ${d.descriptor.model ?? ''}`.toLowerCase()
  if (caps.some((c) => c.id === 'energy_power:measurement')) return 'meter'
  if (has('color_rgb') && (has('effect') || name.includes('strip'))) return 'strip'
  if (has('brightness') || has('color_rgb')) return 'light'
  if (has('on_off')) return name.includes('plug') ? 'plug' : 'switch'
  if (caps.some((c) => c.kind === 'binary_state' && c.deviceClass === 'motion')) return 'motion'
  return 'sensor'
}

const kindIcon: Record<DeviceKind, string> = {
  light: 'bulb',
  strip: 'strip',
  plug: 'plug',
  switch: 'power',
  sensor: 'thermometer',
  motion: 'motion',
  meter: 'geyser',
}

export function deviceIcon(d: DeviceSnapshot, metaIcon?: string): string {
  return metaIcon ?? kindIcon[deviceKind(d)]
}

/** The capability a tile's quick toggle controls. */
export function primaryToggle(d: DeviceSnapshot): Capability | undefined {
  return d.descriptor.capabilities.find((c) => c.kind === 'on_off' && c.writable)
}

export function protocolLabel(adapterId: string): string {
  return adapterId === 'tasmota' ? 'Tasmota' : adapterId === 'mqtt' ? 'ESPHome' : adapterId
}

export function componentLabel(home: Pick<HomeState, 'config'>, deviceId: string, component: string, fallback?: string): string {
  return home.config.devices[deviceId]?.componentNames?.[component] ?? fallback ?? prettify(component)
}

export function formatValue(c: Capability, v: StateValue | undefined): string {
  if (v === undefined || v === null) return '–'
  switch (c.kind) {
    case 'on_off':
      return v === true ? 'On' : 'Off'
    case 'binary_state':
      return v === true ? activeWord(c.deviceClass) : idleWord(c.deviceClass)
    case 'brightness':
      return `${Math.round(Number(v))}%`
    case 'measurement':
      if (typeof v !== 'number') return String(v)
      if (c.unit === 'W') return formatPower(v)
      return `${formatNumber(v)}${c.unit ? (c.unit.startsWith('°') ? c.unit : ` ${c.unit}`) : ''}`
    default:
      return String(v)
  }
}

export function activeWord(deviceClass?: string) {
  return deviceClass === 'motion' ? 'Motion' : deviceClass === 'door' || deviceClass === 'window' ? 'Open' : 'Detected'
}
export function idleWord(deviceClass?: string) {
  return deviceClass === 'motion' ? 'Clear' : deviceClass === 'door' || deviceClass === 'window' ? 'Closed' : 'Clear'
}

/** One-line status for a tile, e.g. "On · 80%", "21.5 °C · Clear", "3.0 kW". */
export function deviceSummary(home: Pick<HomeState, 'devices' | 'pending'>, d: DeviceSnapshot): string {
  if (!d.online) return 'Offline'
  const id = d.descriptor.id
  const caps = d.descriptor.capabilities
  const val = (c: Capability) => effectiveValue(home, id, c.id)
  const kind = deviceKind(d)
  if (kind === 'meter') {
    const p = caps.find((c) => c.id === 'energy_power:measurement')!
    const on = primaryToggle(d)
    const onText = on ? formatValue(on, val(on)) : ''
    return [onText, formatValue(p, val(p))].filter(Boolean).join(' · ')
  }
  const toggles = caps.filter((c) => c.kind === 'on_off')
  if (toggles.length > 1) {
    const onCount = toggles.filter((c) => val(c) === true).length
    return onCount === 0 ? 'All off' : `${onCount} of ${toggles.length} on`
  }
  if (toggles.length === 1) {
    const on = val(toggles[0]) === true
    const bri = caps.find((c) => c.kind === 'brightness')
    if (on && bri && typeof val(bri) === 'number') return `On · ${Math.round(val(bri) as number)}%`
    return on ? 'On' : 'Off'
  }
  const readings = caps
    .filter((c) => (c.kind === 'measurement' && c.deviceClass !== 'signal_strength') || c.kind === 'binary_state')
    .slice(0, 2)
  return readings.map((c) => formatValue(c, val(c))).join(' · ') || 'Ready'
}

/** Colour glow for lights that are on (their colour, or warm white). */
export function glowColor(home: Pick<HomeState, 'devices' | 'pending'>, d: DeviceSnapshot): string | undefined {
  const t = primaryToggle(d)
  if (!t || !d.online || effectiveValue(home, d.descriptor.id, t.id) !== true) return undefined
  const kind = deviceKind(d)
  if (kind !== 'light' && kind !== 'strip') return undefined
  const color = d.descriptor.capabilities.find((c) => c.kind === 'color_rgb')
  const v = color ? effectiveValue(home, d.descriptor.id, color.id) : undefined
  return typeof v === 'string' ? v : '#ffd28a'
}

export function measurementCapabilities(d: DeviceSnapshot): Capability[] {
  return d.descriptor.capabilities.filter((c) => c.kind === 'measurement' || c.kind === 'binary_state' || c.kind === 'on_off')
}
