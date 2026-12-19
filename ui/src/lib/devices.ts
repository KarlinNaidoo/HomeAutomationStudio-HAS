import { formatNumber, formatPower, formatTemperature } from './format'
import type { HomeState } from './homeState'
import { displayName, effectiveValue, prettify } from './homeState'
import type { Capability, DeviceDescriptor, DeviceSnapshot, StateValue } from './types'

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

/**
 * How the device talks to the hub. MQTT discovery is used by ESPHome but also by Zigbee2MQTT,
 * custom firmware and others, so "ESPHome" is only claimed when the device says so.
 */
export function protocolLabel(d: Pick<DeviceDescriptor, 'adapterId' | 'manufacturer' | 'model' | 'firmware' | 'metadata'>): string {
  if (d.adapterId === 'tasmota') return 'Tasmota'
  if (d.adapterId === 'mqtt') {
    const text = [d.manufacturer, d.model, d.firmware, ...Object.values(d.metadata ?? {})].filter(Boolean).join(' ').toLowerCase()
    return text.includes('esphome') ? 'ESPHome' : 'MQTT'
  }
  return d.adapterId
}

/** Energy readings keep their group name only where it carries meaning ("Energy today"); "Energy voltage" reads as "Voltage". */
const ENERGY_KEEP = new Set(['today', 'yesterday', 'total'])
const ENERGY_NAMES: Record<string, string> = { factor: 'Power factor', apparent_power: 'Apparent power', reactive_power: 'Reactive power' }

/** Readable label for a component id or a firmware entity name. */
export function friendlyLabel(name: string): string {
  const m = /^energy[ _-]+(.+)$/i.exec(name.trim())
  if (m) {
    const rest = m[1].toLowerCase().replace(/[ -]+/g, '_')
    if (!ENERGY_KEEP.has(rest)) return ENERGY_NAMES[rest] ?? prettify(rest)
  }
  return /[_]/.test(name) || name === name.toLowerCase() ? prettify(name) : name
}

export function componentLabel(home: Partial<Pick<HomeState, 'config'>>, deviceId: string, component: string, fallback?: string): string {
  return home.config?.devices[deviceId]?.componentNames?.[component] ?? friendlyLabel(fallback ?? component)
}

/** Everyday names for sensor classes. */
const CLASS_NAMES: Record<string, string> = {
  illuminance: 'Light level',
  signal_strength: 'Wi-Fi signal',
  temperature: 'Temperature',
  humidity: 'Humidity',
  pm25: 'PM2.5',
  pm10: 'PM10',
  carbon_dioxide: 'CO₂',
  co2: 'CO₂',
  power: 'Power',
  energy: 'Energy',
  voltage: 'Voltage',
  current: 'Current',
  pressure: 'Pressure',
  battery: 'Battery',
  motion: 'Motion',
  occupancy: 'Occupancy',
  presence: 'Presence',
  door: 'Door',
  window: 'Window',
}

export function classLabel(deviceClass: string): string {
  return CLASS_NAMES[deviceClass] ?? friendlyLabel(deviceClass)
}

const isUptime = (c: Capability) => c.component === 'uptime' || (c.deviceClass === 'duration' && c.unit === 's')

/**
 * What to call one value of a device in charts and lists: "Uptime" (not "Duration"), "Light level"
 * (not "Illuminance"), else the component's name ("Pipe temperature") or its sensor class.
 */
export function capabilityName(home: Partial<Pick<HomeState, 'config'>>, d: DeviceSnapshot, c: Capability): string {
  if (isUptime(c)) return 'Uptime'
  if (c.deviceClass === 'signal_strength' || c.component === 'wifi_signal') return 'Wi-Fi signal'
  const named = home.config?.devices[d.descriptor.id]?.componentNames?.[c.component] ?? d.descriptor.metadata?.[`name.${c.component}`]
  if (named) return friendlyLabel(named)
  if (c.kind === 'measurement' && c.deviceClass) {
    // A raw component id that only repeats the class ("temp", "illuminance", "sensor") says less than the class name.
    const generic = new Set([...c.deviceClass.toLowerCase().split('_'), 'temp', 'hum', 'lux', 'sensor', 'value', 'measurement', 'illuminance'])
    const rest = c.component.toLowerCase().split(/[_\s-]+/).filter((w) => w && !generic.has(w))
    if (rest.length === 0) return classLabel(c.deviceClass)
  }
  return componentLabel(home, d.descriptor.id, c.component)
}

/** capabilityName for a list of values, made unique ignoring case ("Lounge presence" twice -> once each, told apart). */
export function capabilityNames(home: Partial<Pick<HomeState, 'config'>>, d: DeviceSnapshot, caps: Capability[]): Map<string, string> {
  const names = new Map(caps.map((c) => [c.id, capabilityName(home, d, c)]))
  const seen = new Map<string, string>()
  for (const c of caps) {
    const name = names.get(c.id)!
    const key = name.toLowerCase()
    const first = seen.get(key)
    if (first === undefined) {
      seen.set(key, name)
      continue
    }
    // Same name, different case or source: keep one spelling, and tell them apart by what they measure.
    const extra = c.deviceClass ? classLabel(c.deviceClass).toLowerCase() : c.kind === 'on_off' ? 'switch' : c.unit ?? c.kind.replace('_', ' ')
    names.set(c.id, key.includes(extra.toLowerCase()) ? `${first} (${c.unit ?? c.kind.replace('_', ' ')})` : `${first} ${extra}`)
  }
  return names
}

export function isTemperature(c: Capability): boolean {
  return c.kind === 'measurement' && (c.deviceClass === 'temperature' || !!c.unit?.startsWith('°'))
}

/** Temperatures of water, pipes, geysers and tanks are not room temperatures. */
const NON_AIR = /pipe|water|geyser|tank|boiler|pool|probe/i

export function isAirTemperature(d: DeviceSnapshot, c: Capability): boolean {
  if (c.kind !== 'measurement' || c.deviceClass !== 'temperature') return false
  const text = [c.id, c.component, d.descriptor.metadata?.[`name.${c.component}`], d.descriptor.name].filter(Boolean).join(' ')
  return !NON_AIR.test(text)
}

const nameKey = (s: string) => s.trim().toLowerCase()

/**
 * A short tag that tells devices with the same name apart: their room, else "offline" for the stale
 * one, else the end of their id. Undefined when the name is unique.
 */
export function disambiguation(home: Pick<HomeState, 'devices' | 'config'>, deviceId: string): string | undefined {
  const me = home.devices[deviceId]
  if (!me) return undefined
  const key = nameKey(displayName(home, deviceId))
  const twins = Object.values(home.devices).filter((d) => d.descriptor.id !== deviceId && nameKey(displayName(home, d.descriptor.id)) === key)
  if (twins.length === 0) return undefined
  const roomOf = (id: string) => {
    const r = home.config.devices[id]?.roomId
    return home.config.rooms.find((x) => x.id === r)?.name
  }
  const room = roomOf(deviceId)
  if (room && twins.every((t) => roomOf(t.descriptor.id) !== room)) return room
  if (!me.online && twins.some((t) => t.online)) return 'offline'
  if (me.online && twins.every((t) => !t.online)) return room
  return deviceId.split(':').pop()
}

/** Name plus its disambiguation tag, e.g. "Desk lamp (Office)", for option lists and headings. */
export function labelWithTag(home: Pick<HomeState, 'devices' | 'config'>, deviceId: string): string {
  const tag = disambiguation(home, deviceId)
  return tag ? `${displayName(home, deviceId)} (${tag})` : displayName(home, deviceId)
}

/** Drops offline devices whose name exactly matches an online device (a replaced board, an old simulator). */
export function withoutStaleDuplicates<T extends DeviceSnapshot>(home: Pick<HomeState, 'devices' | 'config'>, devices: T[], keep: string[] = []): T[] {
  const onlineNames = new Set(devices.filter((d) => d.online).map((d) => nameKey(displayName(home, d.descriptor.id))))
  return devices.filter((d) => d.online || keep.includes(d.descriptor.id) || !onlineNames.has(nameKey(displayName(home, d.descriptor.id))))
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
      if (c.deviceClass === 'duration' && c.unit === 's') return formatUptime(v)
      if (isTemperature(c)) return `${formatTemperature(v)}${c.unit ? (c.unit.startsWith('°') ? c.unit : ` ${c.unit}`) : '°'}`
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

/** "Door: Open", "Motion: Detected", "Front door: Closed". */
export function labelledBinary(home: Partial<Pick<HomeState, 'config'>>, d: DeviceSnapshot, c: Capability, v: StateValue | undefined): string {
  const dc = c.deviceClass ?? ''
  const comp = componentLabel(home, d.descriptor.id, c.component, d.descriptor.metadata?.[`name.${c.component}`])
  const generic = !comp || comp.toLowerCase() === dc || comp.toLowerCase() === 'binary sensor'
  const label = generic ? (dc ? classLabel(dc) : 'State') : comp
  const value = v === undefined || v === null ? '–' : dc === 'motion' ? (v === true ? 'Detected' : 'Clear') : formatValue(c, v)
  return `${label}: ${value}`
}

/** Short temperature for tiles: "21,6°". */
const shortTemp = (v: StateValue | undefined) => (typeof v === 'number' ? `${formatTemperature(v)}°` : '–')

/**
 * A sensor's readings in one line. Values of the same kind are labelled so they can be told apart
 * ("Air 21,6° · Pipe 47,4°"); a single value of each kind is not ("21,6° · 55%").
 */
export function readingsSummary(home: Pick<HomeState, 'devices' | 'pending'> & Partial<Pick<HomeState, 'config'>>, d: DeviceSnapshot, max = 2): string {
  const id = d.descriptor.id
  const caps = readingCapabilities(d).filter((c) => c.kind === 'measurement')
  const classCount = new Map<string, number>()
  for (const c of caps) classCount.set(c.deviceClass ?? c.unit ?? '', (classCount.get(c.deviceClass ?? c.unit ?? '') ?? 0) + 1)
  const shown = caps.slice(0, max)
  // Two different readings in the same unit ("3 % · 75 %") need their names: "Soil 3 % · Humidity 75,2 %".
  const unitCount = new Map<string, number>()
  for (const c of shown) if (c.unit && !isTemperature(c)) unitCount.set(c.unit, (unitCount.get(c.unit) ?? 0) + 1)
  return shown
    .map((c) => {
      const v = effectiveValue(home, id, c.id)
      const text = isTemperature(c) ? shortTemp(v) : formatValue(c, v)
      if ((classCount.get(c.deviceClass ?? c.unit ?? '') ?? 0) >= 2)
        return `${shortPart(componentLabel(home, id, c.component, d.descriptor.metadata?.[`name.${c.component}`]), c.deviceClass)} ${text}`
      if (c.unit && (unitCount.get(c.unit) ?? 0) >= 2) return `${shortPart(capabilityName(home, d, c), c.deviceClass)} ${text}`
      return text
    })
    .join(' · ')
}

/** "Air temperature" -> "Air", "Pipe temp" -> "Pipe": the part that tells two readings apart. */
function shortPart(label: string, deviceClass?: string): string {
  const words = [deviceClass ?? '', 'temperature', 'temp', 'humidity', 'sensor'].filter(Boolean).map((w) => w.toLowerCase().replace(/_/g, ' '))
  let out = label
  for (const w of words) out = out.replace(new RegExp(`\\b${w}\\b`, 'ig'), '')
  out = out.replace(/\s+/g, ' ').trim()
  return out ? out.charAt(0).toUpperCase() + out.slice(1) : label
}

/** Minutes since the hub last heard from a stale device, as "not heard from in 12 min"; undefined when not stale. */
export function staleHint(d: DeviceSnapshot, now = Date.now()): string | undefined {
  if (!d.stale || !d.online) return undefined
  const s = Math.max(0, Math.round((now - new Date(d.lastSeen).getTime()) / 1000))
  const span = s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min` : s < 86400 ? `${Math.floor(s / 3600)} h` : `${Math.floor(s / 86400)} d`
  return `Not heard from in ${span}`
}

/** One-line status for a tile, e.g. "On · 80%", "Door: Open", "Air 21,6° · Pipe 47,4°", "3,0 kW". */
export function deviceSummary(home: Pick<HomeState, 'devices' | 'pending'> & Partial<Pick<HomeState, 'config'>>, d: DeviceSnapshot): string {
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
  // Sensors lead with their main state ("Door: Open"), even if the board also has a switch (a status LED).
  const binaries = readingCapabilities(d).filter((c) => c.kind === 'binary_state')
  const isLight = caps.some((c) => c.kind === 'brightness' || c.kind === 'color_rgb')
  if (binaries.length > 0 && !isLight) {
    const parts = binaries.slice(0, 2).map((c) => labelledBinary(home, d, c, val(c)))
    const reading = readingsSummary(home, d, 1)
    return [...parts, reading].filter(Boolean).slice(0, 2).join(' · ')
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
  return readingsSummary(home, d) || 'Ready'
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

/** Connection health values (Wi-Fi signal, uptime) shown apart from the device's real readings. */
export function isDiagnostic(c: Capability): boolean {
  return c.deviceClass === 'signal_strength' || c.deviceClass === 'duration' || c.component === 'wifi_signal' || c.component === 'uptime'
}

/** Measurements and sensor states that describe the room or the appliance (not the device's own health). */
export function readingCapabilities(d: DeviceSnapshot): Capability[] {
  return d.descriptor.capabilities.filter((c) => (c.kind === 'measurement' || c.kind === 'binary_state') && !isDiagnostic(c))
}

export function wifiSignal(d: DeviceSnapshot): number | undefined {
  const c = d.descriptor.capabilities.find((x) => x.kind === 'measurement' && (x.deviceClass === 'signal_strength' || x.component === 'wifi_signal'))
  const v = c ? d.state[c.id] : undefined
  return typeof v === 'number' ? v : undefined
}

export function uptimeSeconds(d: DeviceSnapshot): number | undefined {
  const c = d.descriptor.capabilities.find((x) => x.kind === 'measurement' && (x.component === 'uptime' || (x.deviceClass === 'duration' && x.unit === 's')))
  const v = c ? d.state[c.id] : undefined
  return typeof v === 'number' ? v : undefined
}

/** RSSI to 0-4 bars: -50 dBm or better is excellent, -85 dBm or worse barely works. */
export function signalBars(dbm: number): number {
  if (dbm >= -55) return 4
  if (dbm >= -65) return 3
  if (dbm >= -75) return 2
  if (dbm >= -85) return 1
  return 0
}

export function signalWord(dbm: number): string {
  return ['Very weak', 'Weak', 'Fair', 'Good', 'Excellent'][signalBars(dbm)]
}

/** 93784 s -> "1 d 2 h", 3720 s -> "1 h 2 min", 42 s -> "42 s". */
export function formatUptime(seconds: number): string {
  const s = Math.max(0, Math.round(seconds))
  const d = Math.floor(s / 86400)
  const h = Math.floor((s % 86400) / 3600)
  const m = Math.floor((s % 3600) / 60)
  if (d > 0) return `${d} d ${h} h`
  if (h > 0) return `${h} h ${m} min`
  if (m > 0) return `${m} min`
  return `${s} s`
}

/** Short text for a room chip: a sensor's main reading or a meter's power; switchable devices show their switch instead. */
export function chipReading(home: Pick<HomeState, 'devices' | 'pending'>, d: DeviceSnapshot): string | undefined {
  if (!d.online) return undefined
  const id = d.descriptor.id
  const power = d.descriptor.capabilities.find((c) => c.id === 'energy_power:measurement')
  if (power) {
    const v = effectiveValue(home, id, power.id)
    return typeof v === 'number' ? formatPower(v) : undefined
  }
  if (primaryToggle(d)) return undefined
  const caps = readingCapabilities(d)
  const first = caps.find((c) => c.deviceClass === 'temperature') ?? caps.find((c) => c.kind === 'measurement') ?? caps[0]
  if (!first) return undefined
  const v = effectiveValue(home, id, first.id)
  if (typeof v === 'number' && isTemperature(first)) return `${formatTemperature(v)}°`
  return formatValue(first, v)
}
