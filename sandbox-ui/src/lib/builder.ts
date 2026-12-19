import type { BoardSpec, Catalog, DesignCheck, DesignIssue, PartConfig, PartSpec, PinInfo, SupplyOption } from './types'
import { fmtAmps } from './format'

export const has = (p: PinInfo, flag: string) => p.flags.split(', ').includes(flag)
export const risky = (p: PinInfo) => ['Flash', 'Strapping', 'Usb', 'Uart0', 'OnboardLed'].some((f) => has(p, f))

/** Buses several parts can share: every I2C part rides on SDA/SCL, every DS18B20 on one 1-Wire data pin. */
const SHARED = new Set(['I2c', 'OneWire'])

export function slug(s: string) {
  return s.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '') || 'part'
}

/** Whether a pin can do what a role needs (ADC on ADC1, outputs on output-capable pins, never flash pins). */
export function pinFits(board: BoardSpec, spec: PartSpec, role: string, name: string | undefined) {
  const pin = name ? board.pins.find((p) => p.name === name) : undefined
  if (!pin || has(pin, 'Flash')) return false
  if (spec.interface === 'Adc') return has(pin, 'Adc1')
  return spec.outputRoles.includes(role) ? has(pin, 'Output') : has(pin, 'Input')
}

/** Pins already taken by the given parts, and which of them are shared-bus pins (by interface). */
function occupancy(parts: PartConfig[], catalog: Catalog) {
  const used = new Map<string, string>() // pin -> interface of the part on it ('' when exclusive)
  for (const p of parts) {
    const s = catalog.parts.find((x) => x.id === p.part)
    const iface = s && SHARED.has(s.interface) ? s.interface : ''
    for (const pin of Object.values(p.pins)) if (pin && !used.has(pin)) used.set(pin, iface)
  }
  return used
}

/** Picks sensible pins for a new part: I2C on the board's default bus, analog on ADC1, the rest on free safe GPIOs.
 * Never lands on a pin another part already uses, unless both share the same bus (I2C or 1-Wire). */
export function autoPins(board: BoardSpec, spec: PartSpec, parts: PartConfig[], catalog: Catalog): Record<string, string> {
  const used = occupancy(parts, catalog)
  const busOf = (iface: string) => parts.find((p) => catalog.parts.find((x) => x.id === p.part)?.interface === iface)
  const free = (name: string) => !used.has(name)

  if (spec.interface === 'I2c') {
    const bus = busOf('I2c')
    if (bus?.pins.sda && bus.pins.scl) return { sda: bus.pins.sda, scl: bus.pins.scl }
    const okDefault = (n: string) => free(n)
    if (okDefault(board.defaultSda) && okDefault(board.defaultScl)) return { sda: board.defaultSda, scl: board.defaultScl }
  }
  if (spec.interface === 'OneWire') {
    const bus = busOf('OneWire')
    if (bus?.pins.data) return { data: bus.pins.data }
  }
  const pins: Record<string, string> = {}
  const taken = new Set(used.keys())
  for (const role of spec.pinRoles) {
    const preferred = preferredPins(board, spec)
      .map((n) => board.pins.find((p) => p.name === n))
      .find((p) => p && !taken.has(p.name) && pinFits(board, spec, role, p.name))
    const pick = preferred ?? board.pins.find((p) => !taken.has(p.name) && !risky(p) && pinFits(board, spec, role, p.name))
    if (pick) { pins[role] = pick.name; taken.add(pick.name) }
  }
  return pins
}

/** Pins a part should get first, before the generic "first safe GPIO" pick. On an ESP8266 an addressable strip
 * only drives reliably from GPIO3 (the DMA / I2S output) or GPIO2 (UART1); any other pin bit-bangs and flickers. */
export function preferredPins(board: BoardSpec, spec: PartSpec): string[] {
  if (spec.interface === 'LedStrip' && board.family === 'esp8266') return ['GPIO3', 'GPIO2']
  return []
}

/** After switching boards: keep pins that still exist and fit, re-pick for parts that lost theirs or now clash. */
export function repinForBoard(board: BoardSpec, parts: PartConfig[], catalog: Catalog): PartConfig[] {
  const out: PartConfig[] = []
  for (const p of parts) {
    const spec = catalog.parts.find((s) => s.id === p.part)
    if (!spec) { out.push(p); continue }
    const used = occupancy(out, catalog)
    const ok = spec.pinRoles.every((role) => {
      const pin = p.pins[role]
      if (!pinFits(board, spec, role, pin)) return false
      const owner = used.get(pin!)
      return owner === undefined || (owner !== '' && owner === spec.interface)
    })
    out.push(ok ? p : { ...p, pins: autoPins(board, spec, out, catalog) })
  }
  return out
}

/** Friendly default names for the parts list: what the thing does, not the module's part number. */
const FRIENDLY: Record<string, string> = {
  dht22: 'Climate', sht40: 'Climate', bme280: 'Climate', ds18b20: 'Temperature probe', bh1750: 'Light level',
  'hc-sr501': 'Motion', am312: 'Motion', ld2410: 'Presence', reed: 'Door contact', soil: 'Soil moisture',
  ws2812b: 'LED strip', ws2815: 'LED strip', relay: 'Relay', hlw8012: 'Power meter', button: 'Button',
  'wifi-signal': 'WiFi Signal', uptime: 'Uptime',
}

export function friendlyName(spec: PartSpec) {
  if (FRIENDLY[spec.id]) return FRIENDLY[spec.id]
  // Fallback: drop "(…)", leading voltages like "5 V", and trailing "module".
  const n = spec.name.split(' (')[0].replace(/^\d+(\.\d+)?\s*V\s+/i, '').replace(/\s+module$/i, '').trim()
  return n ? n[0].toUpperCase() + n.slice(1) : spec.id
}

/** Default id and name for a new part: ids start with a letter and are unique, names get " 2", " 3"… */
export function newPartIdentity(spec: PartSpec, parts: PartConfig[]) {
  const label = friendlyName(spec)
  let base = slug(label)
  if (!/^[a-z]/.test(base)) base = `${slug(spec.id).replace(/^[^a-z]+/, '') || 'part'}_${base}`.replace(/_+$/, '')
  if (!/^[a-z]/.test(base)) base = `part_${base}`
  let id = base
  for (let i = 2; parts.some((p) => p.id === id); i++) id = `${base}_${i}`
  let name = label
  for (let i = 2; parts.some((p) => p.name === name); i++) name = `${label} ${i}`
  return { id, name }
}

/** Every issue in a check once: check.issues already repeats the circuit plan's issues, so dedupe by level + message. */
export function allIssues(check: DesignCheck | null): DesignIssue[] {
  if (!check) return []
  const seen = new Set<string>()
  return [...check.issues, ...(check.circuit?.issues ?? [])].filter((i) => {
    const k = `${i.level}\u0000${i.message}`
    if (seen.has(k)) return false
    seen.add(k)
    return true
  })
}

/** Older sandboxes send neither code nor category: guess power issues from the wording. */
const legacyPower = (i: DesignIssue) => (i.level === 'error' && /suppl|power|brown|volt|psu|cell|\d\s?V\b/i.test(i.message)) || /brown ?out/i.test(i.message)

/** Error-level power problems in a design check (supply too small, wrong voltage, brown-outs). */
export function powerProblems(check: DesignCheck | null) {
  if (!check) return []
  const issues = allIssues(check)
  const msgs = issues
    .filter((i) => (i.category ? i.level === 'error' && i.category === 'power' : !i.code && legacyPower(i)))
    .map((i) => i.message)
  const overPeak = check.power.supplyMa > 0 && check.power.peakMa > check.power.supplyMa
  // The backend's own "supply too small" issue already says this, in its words.
  if (overPeak && !issues.some((i) => i.code === 'supply.too-small')) {
    msgs.unshift(`Peak draw ${fmtAmps(check.power.peakMa / 1000)} is more than the ${fmtAmps(check.power.supplyMa / 1000)} supply can give.`)
  }
  return [...new Set(msgs)]
}

/** Error-level safety problems (mains wiring, a power meter at mains potential), from the issue category. */
export function safetyProblems(check: DesignCheck | null) {
  return [...new Set(allIssues(check).filter((i) => i.level === 'error' && i.category === 'safety').map((i) => i.message))]
}

/** Error-level wiring issues for the builder footer: category "wiring", or any error with no category (older sandboxes). */
export function wiringErrorCount(check: DesignCheck | null) {
  return allIssues(check).filter((i) => i.level === 'error' && (i.category ? i.category === 'wiring' : true)).length
}

/** What a Flash press must confirm first, in order: safety, then power. Empty means flash straight away. */
export function flashConfirmations(check: DesignCheck | null, isProduct = false): FlashConfirm[] {
  if (isProduct) return []
  const out: FlashConfirm[] = []
  const safety = safetyProblems(check)
  if (safety.length) out.push({ kind: 'safety', reasons: safety })
  const power = powerProblems(check)
  if (power.length) out.push({ kind: 'power', reasons: power })
  return out
}

export interface FlashConfirm { kind: 'safety' | 'power'; reasons: string[] }

/** What the backend planner suggests (newer sandboxes): a catalog supply plus why. All fields optional. */
export interface PlannedSupply extends Partial<SupplyOption> {
  loadMa?: number
  headroomPct?: number
  converters?: string[]
  reason?: string
  isCurrent?: boolean
}

type CheckWithSuggestion = DesignCheck & {
  suggestedSupply?: string | PlannedSupply | null
  power: DesignCheck['power'] & { suggestedSupply?: string | PlannedSupply | null; supplyVolts?: number }
}

/** The highest voltage any load in the design needs (12 V for a WS2815 strip, else 5 V). */
export function neededVolts(check: DesignCheck) {
  return Math.max(5, ...(check.circuit?.strips ?? []).map((s) => s.volts))
}

/** A supply that covers the design: the planner's own suggestion if it gives one, else the smallest USB/PSU option
 * at the highest voltage the loads need, with at least 20 % headroom over the summed peak load. */
export function suggestSupply(check: DesignCheck | null, options: SupplyOption[], current: { supplyKind: string; supplyVolts: number; supplyMa: number }): (SupplyOption & PlannedSupply) | null {
  if (!check) return null
  const c = check as CheckWithSuggestion
  const hasPlanned = 'suggestedSupply' in c || 'suggestedSupply' in (c.power ?? {})
  const planned = c.suggestedSupply ?? c.power?.suggestedSupply
  if (hasPlanned) {
    if (!planned) return null
    if (typeof planned === 'string') return options.find((x) => x.id === planned) ?? null
    if (planned.isCurrent) return null
    const base = planned.id ? options.find((x) => x.id === planned.id) : undefined
    const merged = { ...base, ...planned } as SupplyOption & PlannedSupply
    if (merged.kind == null || merged.volts == null || merged.ma == null) return null
    merged.label = merged.label ?? `${merged.volts} V ${fmtAmps(merged.ma / 1000)}`
    return merged
  }
  if (current.supplyKind === 'mains' || current.supplyKind === 'battery') return null
  const needV = neededVolts(check)
  // Peak load as power, at the supply's own voltage, then as current at the voltage we need.
  const loadW = (check.power.peakMa / 1000) * (c.power.supplyVolts ?? current.supplyVolts)
  const needMa = (loadW / needV) * 1000 * 1.2
  const sameVolts = (v: number) => Math.abs(v - needV) < 0.2
  // Only when there is a problem: wrong voltage for the loads, or the peak is more than the supply gives.
  if (current.supplyVolts >= needV - 0.2 && check.power.peakMa <= check.power.supplyMa) return null
  const pick = options
    .filter((o) => (o.kind === 'usb' || o.kind === 'psu') && sameVolts(o.volts) && o.ma >= needMa)
    .sort((a, b) => a.ma - b.ma)[0]
  return pick ?? null
}
