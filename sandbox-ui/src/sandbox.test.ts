import { applyFeed, type Packet } from './lib/useWorld'
import { pipelineSteps } from './components/Pipeline'
import { lineLevel } from './components/SerialMonitor'
import { autoPins } from './components/DeviceBuilder'
import { newPartIdentity, powerProblems, repinForBoard, suggestSupply } from './lib/builder'
import type { DesignCheck } from './lib/types'
import type { BoardSpec, Catalog, DeviceView, PartConfig, PartSpec, Schematic, StripPlan } from './lib/types'
import { ledTint, stripProfile, stripState } from './lib/circuit'
import { layoutSchematic } from './components/Schematic'
import { supplyId } from './components/SupplyPicker'

const device = (over: Partial<DeviceView> = {}): DeviceView => ({
  id: 'd1', boardName: 'ESP32-C6', nodeName: 'n', hostname: 'n', hubId: 'mqtt:aa', stage: 'Online', reached: [], rssi: -60,
  boots: 1, brownouts: 0, currentMa: 80, mqttConnected: true, readings: {}, contacts: {}, ip: '192.168.1.100',
  power: { idleMa: 80, peakMa: 200, supplyMa: 1000, summary: '' }, issues: [],
  config: { id: 'd1', name: 'N', roomId: 'r', mac: 'AABBCCDDEEFF', board: 'esp32-c6', firmware: 'esphome', parts: [], supplyMa: 1000, supplyVolts: 5, supplyKind: 'usb', powered: true, provisioned: true, wifiSsid: 'HomeNet' },
  ...over,
})

describe('feed buffers', () => {
  it('splits serial lines per device and keeps MQTT packets in order', () => {
    const serial: Record<string, string[]> = {}
    const packets: Packet[] = []
    applyFeed(serial, packets, [
      { seq: 1, kind: 'serial', deviceId: 'a', line: 'boot' },
      { seq: 2, kind: 'mqtt', deviceId: 'a', packet: { outbound: true, topic: 't', payload: 'p', retain: false, at: '' } },
      { seq: 3, kind: 'serial', deviceId: 'b', line: 'hello' },
    ])
    expect(serial).toEqual({ a: ['boot'], b: ['hello'] })
    expect(packets.map((p) => p.seq)).toEqual([2])
  })
})

describe('pipeline', () => {
  it('marks every step done for an online device the hub has stored', () => {
    const steps = pipelineSteps(device({ hub: { discovered: true, online: true, capabilities: 3, storedPoints: 12, storedCapability: 'x' } }), true)
    expect(steps.filter((s) => s.state !== 'done').map((s) => s.key)).toEqual([])
  })

  it('shows a failed Wi-Fi step and pending later steps', () => {
    const steps = pipelineSteps(device({ stage: 'WifiFailed', stageDetail: 'Authentication failed' }), true)
    const byKey = Object.fromEntries(steps.map((s) => [s.key, s.state]))
    expect(byKey.boot).toBe('done')
    expect(byKey.wifi).toBe('failed')
    expect(byKey.mqtt).toBe('pending')
  })

  it('skips mDNS for Tasmota', () => {
    const d = device()
    d.config.firmware = 'tasmota'
    expect(pipelineSteps(d, true).find((s) => s.key === 'mdns')?.state).toBe('skipped')
  })
})

describe('serial colouring', () => {
  it('recognises ESPHome, ESP-IDF and Tasmota lines', () => {
    expect(lineLevel('[12:00:00][W][wifi:741]: WiFi Connection lost')).toBe('warn')
    expect(lineLevel('[12:00:00][E][component:x]: bad')).toBe('error')
    expect(lineLevel('Brownout detector was triggered')).toBe('error')
    expect(lineLevel('rst:0x1 (POWERON_RESET),boot:0x8')).toBe('boot')
    expect(lineLevel('[12:00:00][D][sensor]: x')).toBe('debug')
  })
})

describe('auto wiring', () => {
  const board: BoardSpec = {
    id: 'b', name: 'B', chip: '', family: 'esp32', summary: '', platformBoard: '', firmwares: ['esphome'], idleMa: 0, hasBle: true, isProduct: false,
    defaultSda: 'GPIO21', defaultScl: 'GPIO22',
    pins: [
      { name: 'GPIO0', flags: 'Input, Output, Adc2, Strapping' },
      { name: 'GPIO4', flags: 'Input, Output, Adc2' },
      { name: 'GPIO5', flags: 'Input, Output' },
      { name: 'GPIO34', flags: 'Input, Adc1' },
    ],
  }
  const part = (p: Partial<PartSpec>): PartSpec => ({
    id: 'x', name: 'X', category: 'sensor', summary: '', interface: 'Gpio', pinRoles: ['data'], outputRoles: [], supply: '3.3V', activeMa: 0,
    minIntervalSeconds: 0, warmupSeconds: 0, readFailureRate: 0, entities: [], defaultOptions: {}, notes: [], ...p,
  })
  const catalog: Catalog = { boards: [board], parts: [], supplies: [] }

  it('avoids strapping pins and uses ADC1 for analog parts', () => {
    expect(autoPins(board, part({}), [], catalog)).toEqual({ data: 'GPIO4' })
    expect(autoPins(board, part({ interface: 'Adc', pinRoles: ['aout'] }), [], catalog)).toEqual({ aout: 'GPIO34' })
    expect(autoPins(board, part({ interface: 'I2c', pinRoles: ['sda', 'scl'] }), [], catalog)).toEqual({ sda: 'GPIO21', scl: 'GPIO22' })
  })

  it('never puts an output on an input-only pin', () => {
    const relay = part({ interface: 'Relay', pinRoles: ['in'], outputRoles: ['in'] })
    const used = [{ id: 'a', part: 'x', name: 'a', pins: { data: 'GPIO4' }, options: {} }, { id: 'b', part: 'x', name: 'b', pins: { data: 'GPIO5' }, options: {} }]
    expect(autoPins(board, relay, used, catalog)).toEqual({})
  })

  it('never lands on a pin a 1-Wire or I2C part already uses, but shares the same bus', () => {
    const probe = part({ id: 'ds18b20', interface: 'OneWire', pinRoles: ['data'] })
    const sht = part({ id: 'sht40', interface: 'I2c', pinRoles: ['sda', 'scl'] })
    const cat: Catalog = { boards: [board], parts: [probe, sht, part({ id: 'x' })], supplies: [] }
    const onWire = [{ id: 'temp', part: 'ds18b20', name: 't', pins: { data: 'GPIO4' }, options: {} }]
    expect(autoPins(board, part({}), onWire, cat)).toEqual({ data: 'GPIO5' })
    expect(autoPins(board, probe, onWire, cat)).toEqual({ data: 'GPIO4' })
    const onI2c = [{ id: 'c', part: 'sht40', name: 'c', pins: { sda: 'GPIO4', scl: 'GPIO5' }, options: {} }]
    expect(autoPins(board, part({}), onI2c, cat)).toEqual({ data: 'GPIO34' })
    expect(autoPins(board, sht, onI2c, cat)).toEqual({ sda: 'GPIO4', scl: 'GPIO5' })
  })

  it('re-pins parts whose pins are missing or wrong on a new board', () => {
    const cat: Catalog = { boards: [board], parts: [part({ id: 'x' }), part({ id: 'soil', interface: 'Adc', pinRoles: ['aout'] })], supplies: [] }
    const parts: PartConfig[] = [
      { id: 'a', part: 'x', name: 'a', pins: { data: 'GPIO5' }, options: {} },
      { id: 'b', part: 'x', name: 'b', pins: { data: 'GPIO99' }, options: {} },
      { id: 'c', part: 'soil', name: 'c', pins: { aout: 'GPIO4' }, options: {} },
    ]
    const out = repinForBoard(board, parts, cat)
    expect(out[0].pins).toEqual({ data: 'GPIO5' })
    expect(out[1].pins).toEqual({ data: 'GPIO4' })
    expect(out[2].pins).toEqual({ aout: 'GPIO34' })
  })

  it('gives parts friendly names and ids that start with a letter', () => {
    const relay = part({ id: 'relay', name: '5 V relay module (SRD-05VDC)', category: 'actuator', interface: 'Relay' })
    expect(newPartIdentity(relay, [])).toEqual({ id: 'relay', name: 'Relay' })
    expect(newPartIdentity(relay, [{ id: 'relay', part: 'relay', name: 'Relay', pins: {}, options: {} }])).toEqual({ id: 'relay_2', name: 'Relay 2' })
    expect(newPartIdentity(part({ id: 'soil', name: 'Capacitive soil moisture v1.2' }), []).name).toBe('Soil moisture')
    expect(newPartIdentity(part({ id: '5v-thing', name: '5 V thing' }), []).id).toMatch(/^[a-z]/)
  })
})

describe('power checks', () => {
  const check = (peakMa: number, supplyMa: number, issues: DesignCheck['issues'] = []): DesignCheck => ({
    issues, power: { idleMa: 0, peakMa, supplyMa, summary: '' }, entities: [], config: '',
    circuit: { supply: '', rails: [], bom: [], strips: [], issues: [], schematic: { rails: [], blocks: [], links: [] } },
  })
  const options = [
    { id: 'usb-1', kind: 'usb', volts: 5, ma: 1000, label: '' },
    { id: 'usb-3', kind: 'usb', volts: 5, ma: 3000, label: '' },
    { id: 'psu5-7', kind: 'psu', volts: 5, ma: 7000, label: '' },
  ]
  it('flags a supply that is too small and suggests the smallest one that fits', () => {
    const c = check(4000, 1000)
    expect(powerProblems(c)).toHaveLength(1)
    expect(suggestSupply(c, options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 1000 })?.id).toBe('psu5-7')
    expect(powerProblems(check(400, 1000))).toEqual([])
    expect(suggestSupply(check(400, 1000), options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 1000 })).toBeNull()
  })
  it('counts error-level supply issues', () => {
    expect(powerProblems(check(100, 1000, [{ level: 'error', message: 'A 3.7 V supply is too low for the 5 V loads.' }]))).toHaveLength(1)
    expect(powerProblems(check(100, 1000, [{ level: 'error', message: 'GPIO6 is a flash pin.' }]))).toEqual([])
  })
})

describe('circuit helpers', () => {
  const strip: StripPlan = {
    partId: 'strip', name: 'Strip', chip: 'WS2812B', volts: 5, leds: 300, lengthM: 5, peakA: 18, dropUnfedV: 2.7, feeds: 1, recommendedFeeds: 3,
    endVolts: 2.2, minVolts: 4.5, feedAtM: [0], feedWire: '14 AWG', feedWireDropV: 0.1, fuse: '25 A', psus: 1, data: '', dataFix: '',
  }

  it('drops voltage along a strip fed from one end, less with more feeds', () => {
    // Centre-fed: highest at the feed point, lowest at both ends (I*R*L/8 per section).
    const one = stripProfile(strip, 1)
    expect(Math.max(...one.map((p) => p.v))).toBeCloseTo(4.9, 2)
    expect(one[0].v).toBeCloseTo(3.33, 1)
    expect(one[one.length - 1].v).toBeCloseTo(3.33, 1)
    const three = stripProfile({ ...strip, feeds: 3, feedAtM: [0, 1.67, 3.33] }, 1)
    expect(Math.min(...three.map((p) => p.v))).toBeGreaterThan(4.5)
    expect(stripProfile(strip, 0).every((p) => p.v === 5)).toBe(true)
  })

  it('fades blue first, then green, as a pixel starves', () => {
    expect(ledTint(5, 5)).toEqual([1, 1, 1])
    const [r, g, b] = ledTint(3.9, 5)
    expect(r).toBe(1)
    expect(g).toBeGreaterThan(b)
    expect(b).toBe(0)
  })

  it('reads the live light state the device reports', () => {
    const d = device({ readings: { strip: { on: true, brightness: 255, color: '#ff0000', effect: 'None' } } })
    expect(stripState(d, 'strip').level).toBeCloseTo(1 / 3, 2)
    expect(stripState(d, 'other').on).toBe(false)
  })

  it('lays out the schematic with power on the left and parts on the right', () => {
    const model: Schematic = {
      rails: [{ id: 'src', label: '12 V in', volts: 12, color: '' }],
      blocks: [
        { ref: 'PSU1', title: 'PSU', subtitle: '', kind: 'supply', column: 0, pins: [{ name: '+', net: 'src', kind: 'out' }] },
        { ref: 'U2', title: 'Buck', subtitle: '', kind: 'regulator', column: 0, pins: [] },
        { ref: 'U1', title: 'ESP32', subtitle: '', kind: 'mcu', column: 1, pins: [{ name: 'GPIO4', net: 'GPIO4', kind: 'signal' }] },
        { ref: 'T', title: 'DHT22', subtitle: '', kind: 'part', column: 3, pins: [{ name: 'DATA', net: 'GPIO4', kind: 'signal' }] },
      ],
      links: [{ fromRef: 'U1', fromPin: 'GPIO4', toRef: 'T', toPin: 'DATA', net: 'GPIO4', kind: 'in', inline: [] }],
    }
    const l = layoutSchematic(model)
    const x = (ref: string) => l.placed.find((p) => p.block.ref === ref)!
    expect(x('PSU1').x).toBeLessThan(x('U1').x)
    expect(x('U1').x).toBeLessThan(x('T').x)
    expect(x('U2').y).toBeGreaterThan(x('PSU1').y)
    expect(l.links).toHaveLength(1)
  })

  it('matches a device supply to a catalog option', () => {
    const options = [{ id: 'psu12-8', kind: 'psu', volts: 12, ma: 8500, label: '' }]
    expect(supplyId(options, { supplyKind: 'psu', supplyVolts: 12, supplyMa: 8500 })).toBe('psu12-8')
    expect(supplyId(options, { supplyKind: 'psu', supplyVolts: 12, supplyMa: 1000 })).toBe('custom')
  })
})

describe('round 2', async () => {
  const { preferredPins, neededVolts } = await import('./lib/builder')
  const { fmtAmps, entityKindLabel, optionLabel, supplyKindLabel, fmtSimClock } = await import('./lib/format')
  const { placeLabel } = await import('./lib/labels3d')
  const { roomOptionLabel, hubRoomFor } = await import('./lib/rooms')
  const { packetTime } = await import('./components/TrafficPanel')
  const { readingsStale } = await import('./components/DeviceInspector')

  const part = (p: Partial<PartSpec>): PartSpec => ({
    id: 'x', name: 'X', category: 'sensor', summary: '', interface: 'Gpio', pinRoles: ['data'], outputRoles: [], supply: '3.3V', activeMa: 0,
    minIntervalSeconds: 0, warmupSeconds: 0, readFailureRate: 0, entities: [], defaultOptions: {}, notes: [], ...p,
  })
  const d1: BoardSpec = {
    id: 'esp8266-d1mini', name: 'D1', chip: '', family: 'esp8266', summary: '', platformBoard: '', firmwares: ['esphome'], idleMa: 0, hasBle: false, isProduct: false,
    defaultSda: 'GPIO4', defaultScl: 'GPIO5',
    pins: [
      { name: 'GPIO0', flags: 'Input, Output, Strapping' },
      { name: 'GPIO1', flags: 'Input, Output, Uart0' },
      { name: 'GPIO2', flags: 'Input, Output, Strapping, OnboardLed' },
      { name: 'GPIO3', flags: 'Input, Output, Uart0' },
      { name: 'GPIO4', flags: 'Input, Output' },
      { name: 'GPIO13', flags: 'Input, Output' },
    ],
  }
  const strip = part({ id: 'ws2812b', interface: 'LedStrip', outputRoles: ['data'] })
  const cat: Catalog = { boards: [d1], parts: [strip, part({})], supplies: [] }

  it('wires an LED strip on an ESP8266 to GPIO3, then GPIO2, never a bit-banged pin', () => {
    expect(preferredPins(d1, strip)).toEqual(['GPIO3', 'GPIO2'])
    expect(autoPins(d1, strip, [], cat)).toEqual({ data: 'GPIO3' })
    const one = [{ id: 's', part: 'ws2812b', name: 's', pins: { data: 'GPIO3' }, options: {} }]
    expect(autoPins(d1, strip, one, cat)).toEqual({ data: 'GPIO2' })
    // Other parts still avoid the UART and strapping pins.
    expect(autoPins(d1, part({}), [], cat)).toEqual({ data: 'GPIO4' })
  })

  it('never defaults a classic ESP32 data pin to a strapping pin', () => {
    const esp32: BoardSpec = { ...d1, id: 'esp32-devkit', family: 'esp32', pins: ['0', '2', '5', '12', '15'].map((n) => ({ name: `GPIO${n}`, flags: 'Input, Output, Strapping' })).concat([{ name: 'GPIO16', flags: 'Input, Output' }]) }
    expect(autoPins(esp32, strip, [], cat)).toEqual({ data: 'GPIO16' })
    expect(autoPins(esp32, part({}), [{ id: 'a', part: 'x', name: 'a', pins: { data: 'GPIO16' }, options: {} }], cat)).toEqual({})
  })

  const options = [
    { id: 'usb-2', kind: 'usb', volts: 5, ma: 2000, label: 'USB 5 V 2 A' },
    { id: 'psu5-10', kind: 'psu', volts: 5, ma: 10000, label: '5 V 10 A' },
    { id: 'psu12-2', kind: 'psu', volts: 12, ma: 2000, label: '12 V 2 A' },
    { id: 'psu12-4', kind: 'psu', volts: 12, ma: 4200, label: '12 V 4.2 A' },
  ]
  const stripPlan = (volts: number) => ({ volts } as StripPlan)
  const check = (peakMa: number, supplyMa: number, strips: StripPlan[], extra: object = {}): DesignCheck => ({
    issues: [], power: { idleMa: 0, peakMa, supplyMa, summary: '' }, entities: [], config: '',
    circuit: { supply: '', rails: [], bom: [], strips, issues: [], schematic: { rails: [], blocks: [], links: [] } }, ...extra,
  })

  it('suggests a 12 V supply for a WS2815 strip, with 20 % headroom on the load', () => {
    const c = check(4000, 2000, [stripPlan(12)]) // 4 A at 5 V = 20 W → 1.67 A at 12 V → 2 A with headroom
    expect(neededVolts(c)).toBe(12)
    expect(suggestSupply(c, options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })?.id).toBe('psu12-2')
    // Right voltage but undersized: next size up at 12 V.
    expect(suggestSupply(check(2500, 2000, [stripPlan(12)]), options, { supplyKind: 'psu', supplyVolts: 12, supplyMa: 2000 })?.id).toBe('psu12-4')
    // A 5 V strip still gets a 5 V supply.
    expect(suggestSupply(check(6000, 2000, [stripPlan(5)]), options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })?.id).toBe('psu5-10')
  })

  it('prefers the planner suggestion when the backend sends one', () => {
    const planned = { id: 'psu12-4', label: 'Mean Well LRS-50-12, 12 V 4.2 A', kind: 'psu', volts: 12, ma: 4200, reason: 'Because.', converters: ['5 V buck'], isCurrent: false }
    const s = suggestSupply(check(100, 2000, [], { suggestedSupply: planned }), options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })
    expect(s?.id).toBe('psu12-4')
    expect(s?.reason).toBe('Because.')
    expect(suggestSupply(check(100, 2000, [], { suggestedSupply: { ...planned, isCurrent: true } }), options, { supplyKind: 'psu', supplyVolts: 12, supplyMa: 4200 })).toBeNull()
    // Explicit null from the planner: nothing in the catalog fits, so no fallback guess.
    expect(suggestSupply(check(9e6, 2000, [], { suggestedSupply: null }), options, { supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })).toBeNull()
  })

  it('formats currents one way everywhere', () => {
    expect(fmtAmps(3.8172)).toBe('3.82 A')
    expect(fmtAmps(3.8)).toBe('3.80 A')
    expect(fmtAmps(12.46)).toBe('12.5 A')
    expect(fmtAmps(0.085)).toBe('85 mA')
    expect(powerProblems(check(3817, 2000, []))[0]).toBe('Peak draw 3.82 A is more than the 2.00 A supply can give.')
  })

  it('names supplies, entity kinds and part options for people', () => {
    expect(supplyKindLabel('usb')).toBe('USB')
    expect(pipelineSteps(device({ currentMa: 120 }), true)[0].detail).toBe('0.12 A from a 5 V 1.00 A USB')
    expect(entityKindLabel('Binary', 'door front_door Front door reed')).toBe('Door contact (open/closed)')
    expect(entityKindLabel('Binary', 'motion hall')).toBe('Motion (detected/clear)')
    for (const k of ['feedWireM', 'perMeter', 'ohmPerM', 'holdSeconds', 'leds', 'ratingA', 'water', 'dataWireM', 'loadWatts', 'feeds']) {
      expect(optionLabel(k)).not.toBe(k)
    }
    expect(optionLabel('ohmPerM')).toBe('Strip resistance (Ω/m, loop)')
    expect(optionLabel('ratingA')).toBe('Relay rating (A)')
    expect(optionLabel('someNewKey')).toBe('Some new key')
  })

  it('staggers 3D labels that would overlap', () => {
    const placed: { x: number; y: number; z: number }[] = []
    const a = placeLabel(placed, { x: 1.2, y: 0.75, z: 0.2 })
    const b = placeLabel(placed, { x: 2.7, y: 0.75, z: 0.2 })
    const c = placeLabel(placed, { x: 9, y: 0.75, z: 0.2 })
    expect(a.y).toBe(0.75)
    expect(b.y).toBeGreaterThan(0.75 + 0.4)
    expect(c.y).toBe(0.75)
  })

  it('maps sandbox rooms to the hub default rooms', () => {
    expect(hubRoomFor({ id: 'lounge', name: 'Lounge' })?.id).toBe('living-room')
    expect(roomOptionLabel({ id: 'lounge', name: 'Lounge' })).toBe('Living room (sandbox: Lounge)')
    expect(roomOptionLabel({ id: 'kitchen', name: 'Kitchen' })).toBe('Kitchen')
    expect(roomOptionLabel({ id: 'kids-room', name: 'Kids room' })).toBe('Kids room')
  })

  it('shows MQTT times on the house clock when the sandbox sends them', () => {
    expect(fmtSimClock('2026-12-19T18:10:14.50+02:00')).toBe('18:10:14')
    expect(packetTime({ at: '2026-12-19T07:00:00Z', simAt: '2026-12-19T18:10:14+02:00' })).toBe('18:10:14')
    const serial: Record<string, string[]> = {}
    const packets: Packet[] = []
    applyFeed(serial, packets, [{ seq: 1, kind: 'mqtt', deviceId: 'a', simAt: '2026-12-19T18:00:00+02:00', packet: { outbound: true, topic: 't', payload: '', retain: false, at: '' } }])
    expect(packets[0].simAt).toBe('2026-12-19T18:00:00+02:00')
  })

  it('treats readings as stale while the device is not online', () => {
    expect(readingsStale(device({ stage: 'Booting' }))).toBe(true)
    expect(readingsStale(device())).toBe(false)
    expect(readingsStale(device({ stage: 'Online', readingsStale: true }))).toBe(true)
  })
})

describe('schematic strip matching', async () => {
  const { stripFor } = await import('./components/Schematic')
  it('matches strips by partId on sequential refs, and by ref on older sandboxes', () => {
    const strips = [{ partId: 'led_strip' } as StripPlan]
    const block = (ref: string, partId?: string) => ({ ref, title: '', subtitle: '', kind: 'strip', column: 2, pins: [], partId })
    expect(stripFor(strips, block('LED1', 'led_strip'))).toBe(strips[0])
    expect(stripFor(strips, block('LED_STRIP'))).toBe(strips[0])
    expect(stripFor(strips, block('LED1', 'other'))).toBeUndefined()
  })
})
