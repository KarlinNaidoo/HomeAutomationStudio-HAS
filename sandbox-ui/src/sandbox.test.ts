import { applyFeed, type Packet } from './lib/useWorld'
import { pipelineSteps } from './components/Pipeline'
import { lineLevel } from './components/SerialMonitor'
import { autoPins } from './components/DeviceBuilder'
import type { BoardSpec, Catalog, DeviceView, PartSpec } from './lib/types'

const device = (over: Partial<DeviceView> = {}): DeviceView => ({
  id: 'd1', boardName: 'ESP32-C6', nodeName: 'n', hostname: 'n', hubId: 'mqtt:aa', stage: 'Online', reached: [], rssi: -60,
  boots: 1, brownouts: 0, currentMa: 80, mqttConnected: true, readings: {}, contacts: {}, ip: '192.168.1.100',
  power: { idleMa: 80, peakMa: 200, supplyMa: 1000, summary: '' }, issues: [],
  config: { id: 'd1', name: 'N', roomId: 'r', mac: 'AABBCCDDEEFF', board: 'esp32-c6', firmware: 'esphome', parts: [], supplyMa: 1000, powered: true, provisioned: true, wifiSsid: 'HomeNet' },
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
  const catalog: Catalog = { boards: [board], parts: [] }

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
})
