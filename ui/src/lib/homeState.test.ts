import { describe, expect, it } from 'vitest'
import { emptyHome, groupByComponent, homeReducer } from './homeState'
import type { DeviceDescriptor, DeviceSnapshot } from './types'

const strip: DeviceDescriptor = {
  id: 'mqtt:strip',
  name: 'LED Strip',
  adapterId: 'mqtt',
  capabilities: [
    { id: 'led:on_off', kind: 'on_off', component: 'led', writable: true },
    { id: 'led:brightness', kind: 'brightness', component: 'led', writable: true, min: 0, max: 100 },
  ],
  metadata: {},
}
const snap: DeviceSnapshot = { descriptor: strip, online: true, lastSeen: 't0', state: { 'led:on_off': false } }
const ts = '2026-12-18T10:00:00Z'

describe('homeReducer', () => {
  it('loads a snapshot', () => {
    const s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    expect(Object.keys(s.devices)).toEqual(['mqtt:strip'])
  })

  it('merges partial state changes', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:strip', changes: { 'led:brightness': 40 }, timestamp: ts })
    expect(s.devices['mqtt:strip'].state).toEqual({ 'led:on_off': false, 'led:brightness': 40 })
  })

  it('ignores events for unknown devices without copying state', () => {
    const s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    expect(homeReducer(s, { type: 'state_changed', deviceId: 'nope', changes: { a: 1 }, timestamp: ts })).toBe(s)
  })

  it('tracks availability and logs it once', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    s = homeReducer(s, { type: 'availability_changed', deviceId: 'mqtt:strip', online: false, timestamp: ts })
    const again = homeReducer(s, { type: 'availability_changed', deviceId: 'mqtt:strip', online: false, timestamp: ts })
    expect(s.devices['mqtt:strip'].online).toBe(false)
    expect(again).toBe(s)
    expect(s.activity[0].text).toBe('LED Strip is offline')
  })

  it('re-discovery keeps state for capabilities that still exist', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [{ ...snap, state: { 'led:on_off': true, 'led:brightness': 10 } }] })
    s = homeReducer(s, { type: 'device_added', device: { ...strip, capabilities: [strip.capabilities[0]] }, timestamp: ts })
    expect(s.devices['mqtt:strip'].state).toEqual({ 'led:on_off': true })
  })

  it('removes devices', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    s = homeReducer(s, { type: 'device_removed', deviceId: 'mqtt:strip', timestamp: ts })
    expect(s.devices).toEqual({})
  })

  it('caps the activity log', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    for (let i = 0; i < 80; i++)
      s = homeReducer(s, { type: 'automation_triggered', automationId: `a${i}`, triggerDeviceId: 'x', timestamp: ts })
    expect(s.activity).toHaveLength(50)
    expect(s.activity[0].text).toContain('a79')
  })

  it('logs failed commands with the error', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    s = homeReducer(s, {
      type: 'command_issued',
      command: { deviceId: 'mqtt:strip', capabilityId: 'led:on_off' },
      result: { success: false, error: 'device is offline' },
      source: 'api',
      timestamp: ts,
    })
    expect(s.activity[0]).toMatchObject({ ok: false, text: 'LED Strip: device is offline' })
  })
})

describe('groupByComponent', () => {
  it('groups in order', () => {
    const g = groupByComponent([
      { component: 'a', id: 1 },
      { component: 'b', id: 2 },
      { component: 'a', id: 3 },
    ])
    expect(g.map(([k, v]) => [k, v.length])).toEqual([
      ['a', 2],
      ['b', 1],
    ])
  })
})
