import type { BoardSpec, Catalog, DesignCheck, PartConfig, PartSpec, PinInfo, SupplyOption } from './types'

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
    const pick = board.pins.find((p) => !taken.has(p.name) && !risky(p) && pinFits(board, spec, role, p.name))
    if (pick) { pins[role] = pick.name; taken.add(pick.name) }
  }
  return pins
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

/** Error-level power problems in a design check (supply too small, wrong voltage, brown-outs). */
export function powerProblems(check: DesignCheck | null) {
  if (!check) return []
  const issues = [...check.issues, ...(check.circuit?.issues ?? [])]
  const msgs = issues
    .filter((i) => (i.level === 'error' && /suppl|power|brown|volt|psu|cell|\d\s?V\b/i.test(i.message)) || (/brown ?out/i.test(i.message)))
    .map((i) => i.message)
  if (check.power.supplyMa > 0 && check.power.peakMa > check.power.supplyMa) {
    msgs.unshift(`Peak draw ${(check.power.peakMa / 1000).toFixed(2)} A is more than the ${(check.power.supplyMa / 1000).toFixed(2)} A supply can give.`)
  }
  return [...new Set(msgs)]
}

/** A supply that covers the design: the planner's own suggestion if it gives one, else the smallest catalog
 * option at the same voltage (USB or PSU) with ~20 % headroom over the peak. */
export function suggestSupply(check: DesignCheck | null, options: SupplyOption[], current: { supplyKind: string; supplyVolts: number; supplyMa: number }): SupplyOption | null {
  if (!check) return null
  const planned = (check as DesignCheck & { suggestedSupply?: string | SupplyOption | null }).suggestedSupply
    ?? (check.power as DesignCheck['power'] & { suggestedSupply?: string | SupplyOption | null }).suggestedSupply
  if (planned) {
    const o = typeof planned === 'string' ? options.find((x) => x.id === planned) : planned
    if (o) return o
  }
  if (current.supplyKind === 'mains' || current.supplyKind === 'battery') return null
  const needMa = check.power.peakMa * 1.2
  if (check.power.peakMa <= check.power.supplyMa) return null
  const pick = options
    .filter((o) => (o.kind === 'usb' || o.kind === 'psu') && Math.abs(o.volts - current.supplyVolts) < 0.2 && o.ma >= needMa && o.ma > current.supplyMa)
    .sort((a, b) => a.ma - b.ma)[0]
  return pick ?? null
}
