import { allIssues, flashConfirmations, powerProblems, safetyProblems, wiringErrorCount } from './lib/builder'
import { deviceIcon, readingName, withMm2 } from './lib/format'
import { layoutLabels, type ScreenBox } from './lib/labels3d'
import { stackedRooms } from './lib/rooms'
import type { DesignCheck, DesignIssue, PartConfig, PartSpec } from './lib/types'

const check = (issues: DesignIssue[], planIssues: DesignIssue[] = [], peakMa = 100, supplyMa = 1000): DesignCheck => ({
  issues, power: { idleMa: 0, peakMa, supplyMa, summary: '' }, entities: [], config: '',
  circuit: { supply: '', rails: [], bom: [], strips: [], issues: planIssues, schematic: { rails: [], blocks: [], links: [] } },
})
const hlw: DesignIssue = { level: 'error', code: 'mains.meter-danger', category: 'safety', message: 'The HLW8012 sits at mains potential: its power supply and GPIOs are live.' }
const small: DesignIssue = { level: 'error', code: 'supply.too-small', category: 'power', message: 'The 1 A supply is too small for a 3.2 A peak.' }
const pin: DesignIssue = { level: 'error', code: 'wiring.pin', category: 'wiring', message: 'GPIO6 is a flash pin.' }

describe('issue categories', () => {
  it('dedupes plan issues that check.issues already repeats', () => {
    expect(allIssues(check([small, pin], [small]))).toHaveLength(2)
    expect(wiringErrorCount(check([small, pin], [small, pin]))).toBe(1)
  })
  it('does not call a mains-safety danger a power problem', () => {
    const c = check([hlw])
    expect(powerProblems(c)).toEqual([])
    expect(safetyProblems(c)).toEqual([hlw.message])
    expect(flashConfirmations(c)).toEqual([{ kind: 'safety', reasons: [hlw.message] }])
  })
  it('asks about safety first, then power; products and clean designs flash straight away', () => {
    const c = check([small, hlw], [small], 3200, 1000)
    expect(flashConfirmations(c).map((x) => x.kind)).toEqual(['safety', 'power'])
    // The backend's supply.too-small already says it: no second, synthesized peak message.
    expect(powerProblems(c)).toEqual([small.message])
    expect(flashConfirmations(c, true)).toEqual([])
    expect(flashConfirmations(check([]))).toEqual([])
    expect(flashConfirmations(null)).toEqual([])
  })
  it('uses the wording regex only for old issues with no code', () => {
    expect(powerProblems(check([{ level: 'error', message: 'A 3.7 V supply is too low.' }]))).toHaveLength(1)
    expect(powerProblems(check([{ level: 'error', code: 'config.firmware', message: 'A 3.7 V supply is too low.' }]))).toEqual([])
    expect(powerProblems(check([{ level: 'warning', category: 'power', message: 'Supply has little headroom.' }]))).toEqual([])
  })
  it('counts wiring errors only (errors without a category on old payloads)', () => {
    expect(wiringErrorCount(check([small, hlw, pin, { level: 'warning', category: 'wiring', message: 'w' }]))).toBe(1)
    expect(wiringErrorCount(check([{ level: 'error', message: 'old' }, { level: 'info', message: 'i' }]))).toBe(1)
  })
})

describe('wire gauges', () => {
  it('adds mm² next to AWG once', () => {
    expect(withMm2('18 AWG')).toBe('18 AWG (1.0 mm²)')
    expect(withMm2('18 AWG (1.0 mm²)')).toBe('18 AWG (1.0 mm²)')
    expect(withMm2('18 AWG (0.75/1.0 mm²)')).toBe('18 AWG (0.75/1.0 mm²)')
    expect(withMm2('22 AWG for signals, 14 AWG feeds')).toBe('22 AWG (0.35 mm²) for signals, 14 AWG (2.5 mm²) feeds')
    expect(withMm2('none fits')).toBe('none fits')
  })
})

describe('friendly reading names', () => {
  const parts: PartConfig[] = [
    { id: 'power_meter', part: 'hlw8012', name: 'Power meter', pins: {}, options: {} },
    { id: 'power_meter_2', part: 'hlw8012', name: 'Kettle meter', pins: {}, options: {} },
    { id: 'lamp', part: 'relay', name: 'Desk lamp', pins: {}, options: {} },
  ]
  const specs = [
    { id: 'hlw8012', entities: [{ key: 'current', label: 'Current', kind: 'sensor', unit: 'A', accuracy: 0, resolution: 0 }, { key: 'power', label: 'Power', kind: 'sensor', unit: 'W', accuracy: 0, resolution: 0 }] },
    { id: 'relay', entities: [{ key: 'relay', label: '', kind: 'switch', accuracy: 0, resolution: 0 }] },
  ] as unknown as PartSpec[]
  it('maps keys to the entity names the firmware uses, never raw ids', () => {
    expect(readingName('power_meter_current', parts, specs)).toEqual({ name: 'Power meter Current', unit: 'A' })
    expect(readingName('power_meter_2_power', parts, specs).name).toBe('Kettle meter Power')
    expect(readingName('lamp', parts, specs).name).toBe('Desk lamp')
    expect(readingName('power_meter_current', parts).name).toBe('Power meter current')
    expect(readingName('relay2', []).name).toBe('Relay 2')
    expect(readingName('energy', []).name).toBe('Energy')
    expect(readingName('some_odd_key', []).name).toBe('Some odd key')
  })
})

describe('chip icons', () => {
  const dev = (parts: Partial<PartConfig>[], board = 'esp32-c6', firmware = 'esphome') =>
    ({ config: { board, firmware, parts: parts.map((p, i) => ({ id: `p${i}`, name: '', pins: {}, options: {}, part: '', ...p })) } }) as Parameters<typeof deviceIcon>[0]
  it('follows the main part', () => {
    expect(deviceIcon(dev([{ part: 'wifi-signal' }, { part: 'ws2815' }]))).toBe('🌈')
    expect(deviceIcon(dev([{ part: 'relay', drives: 'light' }]))).toBe('💡')
    expect(deviceIcon(dev([{ part: 'relay', drives: 'pump' }]))).toBe('💧')
    expect(deviceIcon(dev([{ part: 'dht22' }, { part: 'relay', drives: 'appliance' }]))).toBe('🔌')
    expect(deviceIcon(dev([{ part: 'reed' }]))).toBe('🚪')
    expect(deviceIcon(dev([], 'rpi-4', 'pi-agent'))).toBe('🍓')
    expect(deviceIcon(dev([], 'sonoff-pow', 'tasmota'))).toBe('♨')
  })
})

describe('3D label layout', () => {
  const view = { width: 600, height: 400 }
  const hit = (a: ScreenBox, b: ScreenBox) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h
  it('separates overlapping labels and keeps the rest where they are', () => {
    const boxes: ScreenBox[] = [
      { x: 200, y: 150, w: 90, h: 20 }, // Relay
      { x: 220, y: 155, w: 90, h: 20 }, // U3 on top of it
      { x: 450, y: 300, w: 80, h: 20 }, // alone
    ]
    const out = layoutLabels(boxes, view, { margin: 6, gap: 2 })
    const placed = out.map((p, i) => ({ ...boxes[i], ...p }))
    expect(hit(placed[0], placed[1])).toBe(false)
    expect(out[0]).toEqual({ x: 200, y: 150 })
    expect(out[2]).toEqual({ x: 450, y: 300 })
    expect(Math.abs(out[1].y - 155)).toBeLessThan(25)
  })
  it('clamps labels inside the viewport (the PSU label at the left edge)', () => {
    const out = layoutLabels([{ x: -40, y: -5, w: 120, h: 20 }, { x: 560, y: 395, w: 90, h: 20 }], view, { margin: 6 })
    expect(out[0]).toEqual({ x: 6, y: 6 })
    expect(out[1]).toEqual({ x: 600 - 6 - 90, y: 400 - 6 - 20 })
  })
  it('untangles a pile of labels at one spot', () => {
    const boxes = Array.from({ length: 5 }, () => ({ x: 100, y: 200, w: 60, h: 18 }))
    const placed = layoutLabels(boxes, view).map((p, i) => ({ ...boxes[i], ...p }))
    for (let i = 0; i < placed.length; i++) for (let j = i + 1; j < placed.length; j++) expect(hit(placed[i], placed[j])).toBe(false)
    for (const p of placed) { expect(p.y).toBeGreaterThanOrEqual(6); expect(p.y + p.h).toBeLessThanOrEqual(394) }
  })
})

describe('stacked rooms', () => {
  it('orders rooms top row first, then left to right', () => {
    const r = (id: string, x: number, y: number) => ({ id, config: { x, y } })
    expect(stackedRooms([r('c', 0, 3), r('b', 4, 0), r('a', 0, 0)]).map((x) => x.id)).toEqual(['a', 'b', 'c'])
  })
})
