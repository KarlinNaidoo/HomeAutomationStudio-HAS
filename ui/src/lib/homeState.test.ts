import { describe, expect, it } from 'vitest'
import { displayName, effectiveValue, emptyHome, groupByComponent, homeReducer, isPending } from './homeState'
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
    expect(s.activity[0].text).toBe('LED Strip went offline')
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
    for (let i = 0; i < 130; i++)
      s = homeReducer(s, { type: 'automation_triggered', automationId: `a${i}`, triggerDeviceId: 'x', timestamp: ts })
    expect(s.activity).toHaveLength(100)
    expect(s.activity[0].text).toContain('a129')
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
    expect(s.activity[0]).toMatchObject({ kind: 'error', text: 'LED Strip: device is offline' })
  })
})

describe('optimistic commands', () => {
  const base = () => homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })

  it('shows the sent value at once and clears it when the device confirms', () => {
    let s = homeReducer(base(), { type: 'optimistic', deviceId: 'mqtt:strip', capabilityId: 'led:on_off', value: true, now: 0 })
    expect(effectiveValue(s, 'mqtt:strip', 'led:on_off')).toBe(true)
    expect(isPending(s, 'mqtt:strip', 'led:on_off')).toBe(true)
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:strip', changes: { 'led:on_off': true }, timestamp: ts })
    expect(isPending(s, 'mqtt:strip', 'led:on_off')).toBe(false)
    expect(effectiveValue(s, 'mqtt:strip', 'led:on_off')).toBe(true)
  })

  it('reverts when the command fails', () => {
    let s = homeReducer(base(), { type: 'optimistic', deviceId: 'mqtt:strip', capabilityId: 'led:on_off', value: true, now: 0 })
    s = homeReducer(s, {
      type: 'command_issued',
      command: { deviceId: 'mqtt:strip', capabilityId: 'led:on_off' },
      result: { success: false, error: 'timeout' },
      source: 'api',
      timestamp: ts,
    })
    expect(effectiveValue(s, 'mqtt:strip', 'led:on_off')).toBe(false)
  })

  it('expires values the device never confirmed', () => {
    let s = homeReducer(base(), { type: 'optimistic', deviceId: 'mqtt:strip', capabilityId: 'led:on_off', value: true, now: 1000 })
    expect(homeReducer(s, { type: 'expire_pending', now: 2000, maxAgeMs: 4000 })).toBe(s)
    s = homeReducer(s, { type: 'expire_pending', now: 6000, maxAgeMs: 4000 })
    expect(effectiveValue(s, 'mqtt:strip', 'led:on_off')).toBe(false)
  })

  it('clear_pending drops one value', () => {
    let s = homeReducer(base(), { type: 'optimistic', deviceId: 'mqtt:strip', capabilityId: 'led:on_off', value: true, now: 0 })
    s = homeReducer(s, { type: 'clear_pending', deviceId: 'mqtt:strip', capabilityId: 'led:on_off' })
    expect(s.pending).toEqual({})
  })
})

describe('discovery and names', () => {
  it('marks newly discovered devices as fresh once', () => {
    let s = homeReducer(emptyHome, { type: 'device_added', device: strip, timestamp: ts })
    s = homeReducer(s, { type: 'device_added', device: strip, timestamp: ts })
    expect(s.fresh).toEqual(['mqtt:strip'])
    expect(s.activity.filter((a) => a.kind === 'discovered')).toHaveLength(1)
  })

  it('uses the name the user gave the device', () => {
    let s = homeReducer(emptyHome, { type: 'snapshot', devices: [snap] })
    expect(displayName(s, 'mqtt:strip')).toBe('LED Strip')
    s = homeReducer(s, { type: 'config', config: { ...emptyHome.config, devices: { 'mqtt:strip': { name: 'Desk glow', adopted: true, favourite: false, componentNames: {} } } } })
    expect(displayName(s, 'mqtt:strip')).toBe('Desk glow')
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
