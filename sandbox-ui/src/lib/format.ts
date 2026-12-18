import type { DeviceView, Stage } from './types'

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

export function deviceIcon(d: DeviceView) {
  const parts = d.config.parts.map((p) => p.part)
  if (d.config.board === 'sonoff-pow') return '♨'
  if (d.config.board === 'sonoff-b05') return '💡'
  if (d.config.board.startsWith('sonoff')) return '⏻'
  if (parts.includes('ws2812b')) return '🌈'
  if (d.config.firmware === 'pi-agent') return '🍓'
  if (parts.includes('soil')) return '🌱'
  if (parts.includes('ds18b20')) return '🌡'
  if (parts.some((p) => p === 'hc-sr501' || p === 'am312' || p === 'ld2410')) return '👁'
  return '◉'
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
