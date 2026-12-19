import type { DeviceView, StripPlan } from './types'

/** Copper loop resistance of an addressable strip (both rails), ohms per metre. Matches the planner's default. */
export const STRIP_OHM_PER_M = 0.14

/**
 * Voltage along a strip when it shows full white scaled by `level` (0..1).
 * Each section is fed at its centre and the load is spread evenly along it (as the planner assumes).
 */
export function stripProfile(s: StripPlan, level: number, points = 80): { x: number; v: number }[] {
  const out: { x: number; v: number }[] = []
  if (s.lengthM <= 0 || s.feeds <= 0) return out
  const ohm = (s as StripPlan & { ohmPerM?: number }).ohmPerM ?? STRIP_OHM_PER_M
  const segL = s.lengthM / s.feeds
  const half = segL / 2
  const halfA = (s.peakA * level) / s.feeds / 2
  const vFeed = s.volts - s.feedWireDropV * level
  for (let i = 0; i <= points; i++) {
    const x = (s.lengthM * i) / points
    const seg = Math.min(s.feeds - 1, Math.floor(x / segL))
    const u = Math.min(half, Math.abs(x - (seg + 0.5) * segL))
    const drop = ohm * halfA * (u - (u * u) / (2 * half))
    out.push({ x, v: vFeed - drop })
  }
  return out
}

/**
 * How an under-powered pixel renders: blue LEDs need about 3 V forward plus the driver's headroom,
 * so they fade first, then green; red keeps going longest. Returns channel multipliers 0..1.
 */
export function ledTint(volts: number, nominal: number): [number, number, number] {
  const v = nominal >= 10 ? (volts / nominal) * 5 : volts // WS2815 regulates internally; map its margin onto 5 V behaviour
  const clamp = (n: number) => Math.max(0, Math.min(1, n))
  return [clamp((v - 2.6) / 0.6), clamp((v - 3.7) / 0.6), clamp((v - 4.1) / 0.45)]
}

/** The light state the device reports for a strip part: on/brightness/colour. */
export function stripState(d: DeviceView | undefined, partId: string): { on: boolean; level: number; color: [number, number, number] } {
  const r = d?.readings[partId] as { on?: boolean; brightness?: number; color?: string; effect?: string } | undefined
  if (!r || typeof r !== 'object' || !r.on) return { on: false, level: 0, color: [0, 0, 0] }
  const hex = r.color ?? '#ffffff'
  const c: [number, number, number] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255) as [number, number, number]
  const b = (r.brightness ?? 255) / 255
  const effect = r.effect && r.effect !== 'None'
  const level = b * (effect ? 0.4 : (c[0] + c[1] + c[2]) / 3)
  return { on: true, level, color: c.map((x) => x * b) as [number, number, number] }
}

export const fmtA = (a: number) => (a >= 1 ? `${a.toFixed(a >= 10 ? 0 : 1)} A` : `${Math.round(a * 1000)} mA`)

/** Colour for a rail by its voltage (mains, 24 V, 12 V, 5 V, 3.3 V). */
export function railColor(volts: number) {
  if (volts >= 100) return '#ff8a5c'
  if (volts >= 20) return '#ff6b9a'
  if (volts >= 11) return '#f5b445'
  if (volts >= 4.5) return '#ff6b6b'
  if (volts > 0) return '#ffa94d'
  return '#9aa7bf'
}
