import { describe, expect, it } from 'vitest'
import { deviceSummary } from './devices'
import { emptyHome, homeReducer, type HomeState } from './homeState'
import type { Capability, DeviceDescriptor, DeviceSnapshot } from './types'
import { visibleMeters } from '../pages/EnergyPage'
import { pickerLabel } from '../pages/AutomationsPage'

const desc = (id: string, name: string, capabilities: Capability[]): DeviceDescriptor => ({ id, name, adapterId: 'mqtt', capabilities, metadata: {} })
const snap = (d: DeviceDescriptor, state: DeviceSnapshot['state'] = {}, online = true): DeviceSnapshot => ({ descriptor: d, online, lastSeen: '2026-12-19T06:00:00Z', state })
const home = (devices: DeviceSnapshot[]): HomeState => homeReducer(emptyHome, { type: 'snapshot', devices })
const relay: Capability = { id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }
const power: Capability = { id: 'energy_power:measurement', kind: 'measurement', component: 'energy_power', writable: false, unit: 'W', deviceClass: 'power' }

describe('round 3', () => {
  it('labels two readings in the same unit', () => {
    const soil: Capability = { id: 'soil_moisture:measurement', kind: 'measurement', component: 'soil_moisture', writable: false, unit: '%', deviceClass: 'moisture' }
    const hum: Capability = { id: 'humidity:measurement', kind: 'measurement', component: 'humidity', writable: false, unit: '%', deviceClass: 'humidity' }
    const d = snap(desc('mqtt:plant', 'Plant', [soil, hum]), { 'soil_moisture:measurement': 3, 'humidity:measurement': 75.2 })
    expect(deviceSummary(home([d]), d)).toBe('Soil 3 % · Humidity 75,2 %')
    const temp: Capability = { id: 'temperature:measurement', kind: 'measurement', component: 'temperature', writable: false, unit: '°C', deviceClass: 'temperature' }
    const d2 = snap(desc('mqtt:room', 'Room', [temp, hum]), { 'temperature:measurement': 21.6, 'humidity:measurement': 55 })
    expect(deviceSummary(home([d2]), d2)).toBe('21,6° · 55 %')
  })

  it('hides an offline duplicate meter without data', () => {
    const online = snap(desc('tasmota:new', 'Geyser', [relay, power]))
    const old = snap(desc('tasmota:old', 'Geyser', [relay, power]), {}, false)
    const other = snap(desc('tasmota:pool', 'Pool pump', [relay, power]), {}, false)
    const h = home([online, old, other])
    const m = (deviceId: string, kwh = 0) => ({ deviceId, name: 'x', days: [{ date: '2026-12-19', kwh }] })
    expect(visibleMeters(h, [m('tasmota:new'), m('tasmota:old'), m('tasmota:pool')]).map((x) => x.deviceId)).toEqual(['tasmota:new', 'tasmota:pool'])
    expect(visibleMeters(h, [m('tasmota:new'), m('tasmota:old', 1.2)]).map((x) => x.deviceId)).toEqual(['tasmota:new', 'tasmota:old'])
  })

  it('marks offline devices in pickers once', () => {
    const lamp = snap(desc('mqtt:lamp', 'Lamp', [relay]), {}, false)
    const twinOn = snap(desc('mqtt:g1', 'Geyser', [relay]))
    const twinOff = snap(desc('mqtt:g2', 'Geyser', [relay]), {}, false)
    const h = home([lamp, twinOn, twinOff])
    expect(pickerLabel(h, lamp)).toBe('Lamp (offline)')
    expect(pickerLabel(h, twinOff)).toBe('Geyser (offline)')
    expect(pickerLabel(h, twinOn)).toBe('Geyser')
  })
})
