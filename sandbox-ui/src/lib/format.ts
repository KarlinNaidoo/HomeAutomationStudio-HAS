import type { DeviceView, PartConfig, PartSpec, Stage } from './types'

/** Simulated time is sent with the house's UTC offset; show it as wall-clock time in that zone. */
export function formatSimTime(iso: string) {
  const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(iso)
  if (!m) return { day: '', time: iso }
  const date = new Date(Date.UTC(+m[1], +m[2] - 1, +m[3]))
  const day = date.toLocaleDateString('en-ZA', { weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC' })
  return { day, time: `${m[4]}:${m[5]}` }
}

export const STAGE_LABEL: Record<Stage, string> = {
  Off: 'Powered off',
  Booting: 'Booting',
  Provisioning: 'Waiting for Wi-Fi setup',
  WifiScanning: 'Scanning Wi-Fi',
  WifiConnecting: 'Joining Wi-Fi',
  WifiFailed: 'Wi-Fi failed',
  Dhcp: 'Getting an IP (DHCP)',
  Mdns: 'Announcing on mDNS',
  MqttConnecting: 'Connecting to broker',
  MqttFailed: 'Broker unreachable',
  Online: 'Online',
}

export type Tone = 'ok' | 'busy' | 'warn' | 'bad' | 'off'

export function stageTone(s: Stage): Tone {
  switch (s) {
    case 'Online': return 'ok'
    case 'Off': return 'off'
    case 'WifiFailed':
    case 'MqttFailed': return 'bad'
    case 'Provisioning': return 'warn'
    default: return 'busy'
  }
}

export function signalBars(rssi: number) {
  return rssi > -60 ? 4 : rssi > -70 ? 3 : rssi > -80 ? 2 : rssi > -90 ? 1 : 0
}

/** Icon for a part on its own, or null for parts that say nothing about what the device is for. */
function partIcon(part: string, drives?: string | null): string | null {
  switch (part) {
    case 'ws2812b': case 'ws2815': return '🌈'
    case 'relay':
      switch (drives) {
        case 'light': return '💡'
        case 'heater': case 'geyser': return '♨'
        case 'pump': return '💧'
        default: return '🔌'
      }
    case 'hlw8012': return '⚡'
    case 'soil': return '🌱'
    case 'ds18b20': case 'dht22': case 'sht40': case 'bme280': return '🌡'
    case 'hc-sr501': case 'am312': case 'ld2410': return '👁'
    case 'reed': return '🚪'
    case 'bh1750': return '☀'
    case 'button': return '🔘'
    default: return null
  }
}

/** Parts in the order that best says what a device is: what it drives first, then what it senses. */
const ICON_RANK = ['ws2812b', 'ws2815', 'relay', 'hlw8012', 'soil', 'ld2410', 'hc-sr501', 'am312', 'reed', 'ds18b20', 'dht22', 'sht40', 'bme280', 'bh1750', 'button']

/** Chip icon from the device's main part (LED strip, relay and what it drives, sensor), else its board. */
export function deviceIcon(d: Pick<DeviceView, 'config'>) {
  if (d.config.board === 'sonoff-pow') return '♨'
  if (d.config.board === 'sonoff-b05') return '💡'
  if (d.config.board.startsWith('sonoff')) return '⏻'
  const parts = d.config.parts
  for (const id of ICON_RANK) {
    const p = parts.find((x) => x.part === id)
    if (p) return partIcon(p.part, p.drives) ?? '◉'
  }
  if (d.config.firmware === 'pi-agent') return '🍓'
  return '◉'
}

/** Metric cross-section for a wire gauge, as sold locally. */
const AWG_MM2: Record<number, string> = { 26: '0.14', 24: '0.25', 22: '0.35', 20: '0.5', 18: '1.0', 16: '1.5', 14: '2.5', 12: '4', 10: '6' }

/** "18 AWG" → "18 AWG (1.0 mm²)". Leaves gauges that already carry a metric size, and unknown gauges, alone. */
export function withMm2(text: string) {
  return text.replace(/\b(\d{1,2})\s?AWG\b(?!\s*\([^)]*mm²)/g, (m, n: string) => (AWG_MM2[+n] ? `${n} AWG (${AWG_MM2[+n]} mm²)` : m))
}

const humanize = (s: string) => {
  const w = s.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/[_-]+/g, ' ').trim()
  return w ? w[0].toUpperCase() + w.slice(1) : s
}

/** Built-in readings of Tasmota products and other keys that are not part ids. */
const READING_NAME: Record<string, string> = { power: 'Power', energy: 'Energy', voltage: 'Voltage', current: 'Current' }

/**
 * Friendly name for a reading key, the way the firmware names the entity: a part with one entity reads as the part's
 * name ("Desk lamp"), others as part name plus the entity label ("Power meter Current"). Keys are `partId` or
 * `partId_entityKey`. Unknown keys are made readable rather than shown raw.
 */
export function readingName(key: string, parts: PartConfig[], specs: PartSpec[] = []): { name: string; unit?: string } {
  const owner = parts
    .filter((p) => key === p.id || key.startsWith(`${p.id}_`))
    .sort((a, b) => b.id.length - a.id.length)[0]
  if (owner) {
    const spec = specs.find((s) => s.id === owner.part)
    if (key === owner.id) return { name: owner.name, unit: spec?.entities.length === 1 ? spec.entities[0].unit ?? undefined : undefined }
    const ek = key.slice(owner.id.length + 1)
    const ent = spec?.entities.find((e) => e.key === ek)
    return { name: `${owner.name} ${ent?.label || humanize(ek).toLowerCase()}`, unit: ent?.unit ?? undefined }
  }
  const relay = /^relay(\d+)$/.exec(key)
  if (relay) return { name: `Relay ${relay[1]}` }
  return { name: READING_NAME[key] ?? humanize(key) }
}

export function fmtValue(v: unknown): string {
  if (v === null || v === undefined) return '—'
  if (typeof v === 'boolean') return v ? 'ON' : 'OFF'
  if (typeof v === 'number') return Number.isInteger(v) ? String(v) : v.toFixed(2).replace(/\.?0+$/, '')
  if (typeof v === 'object') {
    const o = v as Record<string, unknown>
    if ('on' in o) return `${o.on ? 'ON' : 'OFF'} · ${Math.round(((o.brightness as number) ?? 0) / 2.55)}% · ${o.color}${o.effect && o.effect !== 'None' ? ` · ${o.effect}` : ''}`
    return JSON.stringify(v)
  }
  return String(v)
}

export function ago(iso?: string | null) {
  if (!iso) return ''
  const s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000))
  if (s < 60) return `${s}s`
  if (s < 3600) return `${Math.floor(s / 60)}m ${s % 60}s`
  return `${Math.floor(s / 3600)}h ${Math.floor((s % 3600) / 60)}m`
}

/** One way to show a current everywhere: 3.82 A below 10 A, 12.5 A above, 85 mA below 0.1 A. */
export function fmtAmps(a: number) {
  if (!Number.isFinite(a)) return '—'
  if (Math.abs(a) < 0.1) return `${Math.round(a * 1000)} mA`
  return `${a.toFixed(Math.abs(a) < 10 ? 2 : 1)} A`
}

/** Human name for a supply kind as stored on a device ("usb" → "USB"). */
export function supplyKindLabel(kind?: string | null) {
  switch (kind) {
    case 'usb': return 'USB'
    case 'psu': return 'PSU'
    case 'mains': return 'mains module'
    case 'battery': return 'battery'
    default: return 'supply'
  }
}

/** House-clock time with seconds (HH:MM:SS) from a sim-time ISO string with its offset. */
export function fmtSimClock(iso: string) {
  const m = /T(\d{2}):(\d{2})(?::(\d{2}))?/.exec(iso)
  return m ? `${m[1]}:${m[2]}:${m[3] ?? '00'}` : iso
}

/** What the hub will see, in words: "Door contact (open/closed)" rather than "BINARY". */
export function entityKindLabel(kind: string, hint = '') {
  const k = kind.toLowerCase()
  const id = hint.toLowerCase()
  if (k === 'binary') {
    if (/window/.test(id)) return 'Window contact (open/closed)'
    if (/contact|door|window|reed/.test(id)) return 'Door contact (open/closed)'
    if (/motion|pir/.test(id)) return 'Motion (detected/clear)'
    if (/presence|occupan/.test(id)) return 'Presence (home/away)'
    if (/button/.test(id)) return 'Button (pressed/released)'
    return 'On/off sensor'
  }
  if (k === 'sensor') return 'Reading'
  if (k === 'light') return 'Light (on/off, brightness, colour)'
  if (k === 'switch') return 'Switch (on/off)'
  return kind[0]?.toUpperCase() + kind.slice(1).toLowerCase()
}

/** Labels for every part option key in the catalog; unknown keys get a readable fallback. */
export const OPTION_LABEL: Record<string, string> = {
  leds: 'LEDs',
  perMeter: 'LEDs per metre',
  dataWireM: 'Data cable (m)',
  feedWireM: 'PSU to strip (m)',
  feeds: 'Power feeds (0 = auto)',
  ohmPerM: 'Strip resistance (Ω/m, loop)',
  ratingA: 'Relay rating (A)',
  holdSeconds: 'Hold (s)',
  water: 'On geyser pipe (1/0)',
  loadWatts: 'Load (W)',
  interval: 'Interval (s)',
  lampLux: 'Lamp (lx)',
}

export function optionLabel(key: string) {
  if (OPTION_LABEL[key]) return OPTION_LABEL[key]
  const words = key.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/[_-]+/g, ' ').toLowerCase()
  return words[0].toUpperCase() + words.slice(1)
}
