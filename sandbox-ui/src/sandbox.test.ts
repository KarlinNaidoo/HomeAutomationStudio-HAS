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
