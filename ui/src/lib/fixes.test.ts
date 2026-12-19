import { describe, expect, it } from 'vitest'
import { disambiguation, friendlyLabel, isAirTemperature, labelWithTag, protocolLabel, withoutStaleDuplicates } from './devices'
import { formatDecimal, formatKwh, formatMoney, formatNumber, monthlyEstimateKwh, plural, uniqueId } from './format'
import { activityText, emptyHome, homeReducer, prettyName } from './homeState'
import { climateOf, newRoomPlacement } from './rooms'
import type { DeviceDescriptor, DeviceSnapshot, HomeConfig } from './types'
import { tickLabel, timeTicks } from '../components/charts/LineChart'
import { primaryChartCapability } from '../components/DeviceDrawer'
import { capLabel, describeAction, describeMatch, ruleProblem } from '../pages/AutomationsPage'

const ts = '2026-12-18T10:00:00Z'
const desc = (id: string, name: string, extra: Partial<DeviceDescriptor> = {}): DeviceDescriptor => ({
  id,
  name,
  adapterId: 'mqtt',
  capabilities: [{ id: 'light:on_off', kind: 'on_off', component: 'light', writable: true }],
  metadata: {},
  ...extra,
})
const snap = (d: DeviceDescriptor, online = true, state: DeviceSnapshot['state'] = {}): DeviceSnapshot => ({ descriptor: d, online, lastSeen: ts, state })
const withConfig = (devices: DeviceSnapshot[], config: Partial<HomeConfig> = {}) => {
  let s = homeReducer(emptyHome, { type: 'snapshot', devices })
  s = homeReducer(s, { type: 'config', config: { ...emptyHome.config, ...config } })
  return s
}

describe('one number format (en-ZA)', () => {
  it('uses a decimal comma for kWh, numbers and rands alike', () => {
    expect(formatDecimal(2.5, 2, 2)).toBe('2,50')
    expect(formatKwh(12.345)).toMatch(/^12,3[45] kWh$/)
    expect(formatNumber(21.44)).toBe('21,4')
    expect(formatNumber(1013)).toMatch(/^1\s?013$/)
    expect(formatMoney(12.5)).toMatch(/12,50/)
    expect(formatDecimal(-0.01, 1)).toBe('0')
  })

  it('pluralises counts', () => {
    expect(plural(1, 'device')).toBe('1 device')
    expect(plural(3, 'device')).toBe('3 devices')
    expect(plural(0, 'device')).toBe('0 devices')
  })
})

describe('monthly estimate', () => {
  it('averages over the days in the series, counting zero-use days', () => {
    const week: [string, number][] = [['d1', 0], ['d2', 0], ['d3', 0], ['d4', 0], ['d5', 2], ['d6', 4], ['d7', 3]]
    // 9 kWh over 7 days of data (4 of them with no use) -> 9 / 7 * 30.
    expect(monthlyEstimateKwh(week)).toBeCloseTo((9 / 7) * 30)
    // Days missing from the series (no data at all) don't drag the average down.
    expect(monthlyEstimateKwh([['d5', 2], ['d6', 4], ['d7', 3]])).toBeCloseTo(90)
    expect(monthlyEstimateKwh([])).toBe(0)
  })
})

describe('new rooms', () => {
  it('gets a unique slug and goes after the last room', () => {
    const rooms = [
      { id: 'study', order: 0 },
      { id: 'study-2', order: 5 },
      { id: 'kitchen', order: 2 },
    ]
    expect(newRoomPlacement(rooms, 'Study')).toEqual({ id: 'study-3', order: 6 })
    expect(newRoomPlacement(rooms, 'Lounge')).toEqual({ id: 'lounge', order: 6 })
    expect(newRoomPlacement([], 'Lounge')).toEqual({ id: 'lounge', order: 0 })
    expect(uniqueId('a', ['a', 'a-2'])).toBe('a-3')
  })
})

describe('protocol label', () => {
  it('only says ESPHome when the device says so', () => {
    expect(protocolLabel(desc('mqtt:a', 'A', { manufacturer: 'espressif', model: 'ESPHome Node' }))).toBe('ESPHome')
    expect(protocolLabel(desc('mqtt:a', 'A', { metadata: { sw: 'esphome 2026.1' } }))).toBe('ESPHome')
    expect(protocolLabel(desc('mqtt:a', 'A', { manufacturer: 'Acme', model: 'Strip v2' }))).toBe('MQTT')
    expect(protocolLabel(desc('tasmota:a', 'A', { adapterId: 'tasmota' }))).toBe('Tasmota')
  })
})

describe('names', () => {
  it('keeps names as given unless they are raw ids', () => {
    expect(prettyName('CUST-Desk Strip')).toBe('CUST-Desk Strip')
    expect(prettyName('QA-fwmismatch')).toBe('QA-fwmismatch')
    expect(prettyName('kitchen_cabinet_strip')).toBe('Kitchen cabinet strip')
    expect(prettyName('led-strip')).toBe('LED strip')
  })

  it('drops a redundant energy prefix from reading labels', () => {
    expect(friendlyLabel('energy_current')).toBe('Current')
    expect(friendlyLabel('Energy voltage')).toBe('Voltage')
    expect(friendlyLabel('energy_today')).toBe('Energy today')
    expect(friendlyLabel('energy_factor')).toBe('Power factor')
    expect(friendlyLabel('Cabinet Strip')).toBe('Cabinet Strip')
  })
})

describe('room temperature', () => {
  it('ignores geyser, pipe and water temperatures', () => {
    const t = (component: string) => ({ id: `${component}:measurement`, kind: 'measurement' as const, component, writable: false, unit: '°C', deviceClass: 'temperature' })
    const room = snap(desc('mqtt:r', 'Bedroom sensor', { capabilities: [t('temperature')] }), true, { 'temperature:measurement': 20 })
    const geyser = snap(desc('mqtt:g', 'Geyser monitor', { capabilities: [t('temperature')] }), true, { 'temperature:measurement': 60 })
    const pipe = snap(desc('mqtt:p', 'Plant room', { capabilities: [t('pipe_temp')] }), true, { 'pipe_temp:measurement': 45 })
    expect(climateOf([room, geyser, pipe]).temperature).toBe(20)
    expect(isAirTemperature(pipe, pipe.descriptor.capabilities[0])).toBe(false)
  })
})

describe('duplicate devices', () => {
  const rooms = [
    { id: 'office', name: 'Office', icon: 'desk', order: 0 },
    { id: 'bedroom', name: 'Bedroom', icon: 'bed', order: 1 },
  ]
  it('tags same-named devices by room, then by offline', () => {
    const h = withConfig([snap(desc('mqtt:a', 'Desk Lamp')), snap(desc('mqtt:b', 'Desk Lamp')), snap(desc('mqtt:c', 'Desk Lamp'), false)], {
      rooms,
      devices: {
        'mqtt:a': { roomId: 'office', adopted: true, favourite: false, componentNames: {} },
        'mqtt:b': { roomId: 'bedroom', adopted: true, favourite: false, componentNames: {} },
      },
    })
    expect(labelWithTag(h, 'mqtt:a')).toBe('Desk Lamp (Office)')
    expect(disambiguation(h, 'mqtt:b')).toBe('Bedroom')
    expect(disambiguation(h, 'mqtt:c')).toBe('offline')
  })

  it('hides an offline exact duplicate of an online device unless it is in use', () => {
    const online = snap(desc('mqtt:new', 'Bedside Lamp'))
    const stale = snap(desc('mqtt:old', 'Bedside Lamp'), false)
    const other = snap(desc('mqtt:x', 'Porch light'), false)
    const h = withConfig([online, stale, other])
    expect(withoutStaleDuplicates(h, [online, stale, other]).map((d) => d.descriptor.id)).toEqual(['mqtt:new', 'mqtt:x'])
    expect(withoutStaleDuplicates(h, [online, stale], ['mqtt:old'])).toHaveLength(2)
  })
})

describe('activity feed', () => {
  it('names the automation and says on or off', () => {
    let s = withConfig([snap(desc('mqtt:lamp', 'Bedside Lamp'))])
    s = homeReducer(s, { type: 'automation_triggered', automationId: 'night-light-x1', triggerDeviceId: 'mqtt:lamp', timestamp: ts })
    expect(s.activity[0].text).toBe('Automation “night-light-x1” ran')
    s = homeReducer(s, { type: 'automation_names', names: { 'night-light-x1': 'Night light' } })
    expect(activityText(s, s.activity[0])).toBe('Automation “Night light” ran')
    s = homeReducer(s, {
      type: 'command_issued',
      command: { deviceId: 'mqtt:lamp', capabilityId: 'light:on_off', value: false },
      result: { success: true },
      source: 'ui',
      timestamp: ts,
    })
    expect(s.activity[0].text).toBe('Bedside Lamp: Light turned off')
  })
})

describe('automation wording', () => {
  const lamp = snap(desc('mqtt:lamp', 'Bedside Lamp', { metadata: { 'name.light': 'Bedside Lamp' } }))
  const strip = snap(desc('mqtt:strip', 'Kitchen Cabinet Strip', { metadata: { 'name.light': 'Cabinet Strip' } }))
  const h = withConfig([lamp, strip])

  it('does not repeat the device name', () => {
    expect(describeMatch(h, { deviceId: 'mqtt:lamp', capabilityId: 'light:on_off', equalTo: true })).toBe('Bedside Lamp power becomes On')
    expect(capLabel(h, 'mqtt:strip', strip.descriptor.capabilities[0])).toBe('Power')
    expect(describeAction(h, { deviceId: 'mqtt:strip', capabilityId: 'light:on_off', value: false })).toBe('turn off Kitchen Cabinet Strip')
  })

  it('blocks saving incomplete conditions and actions', () => {
    const base = { id: '', name: 'Night', enabled: true, trigger: { deviceId: 'mqtt:lamp', capabilityId: 'light:on_off' }, conditions: [], actions: [{ deviceId: 'mqtt:strip', capabilityId: 'light:on_off', value: true }], cooldownMs: 0 }
    expect(ruleProblem(base)).toBeUndefined()
    expect(ruleProblem({ ...base, conditions: [{ deviceId: '', capabilityId: '' }] })).toMatch(/condition/)
    expect(ruleProblem({ ...base, actions: [{ deviceId: 'mqtt:strip', capabilityId: '', value: true }] })).toMatch(/action/)
  })
})

describe('device history', () => {
  it('opens on the main capability, not Wi-Fi or uptime', () => {
    const d = snap(
      desc('mqtt:l', 'Lamp', {
        capabilities: [
          { id: 'wifi_signal:measurement', kind: 'measurement', component: 'wifi_signal', writable: false, deviceClass: 'signal_strength' },
          { id: 'uptime:measurement', kind: 'measurement', component: 'uptime', writable: false, deviceClass: 'duration', unit: 's' },
          { id: 'light:on_off', kind: 'on_off', component: 'light', writable: true },
        ],
      }),
    )
    expect(primaryChartCapability(d, d.descriptor.capabilities)?.id).toBe('light:on_off')
    const sensor = snap(
      desc('mqtt:s', 'Sensor', {
        capabilities: [
          { id: 'wifi_signal:measurement', kind: 'measurement', component: 'wifi_signal', writable: false, deviceClass: 'signal_strength' },
          { id: 'hum:measurement', kind: 'measurement', component: 'hum', writable: false, deviceClass: 'humidity' },
          { id: 'temp:measurement', kind: 'measurement', component: 'temp', writable: false, deviceClass: 'temperature' },
        ],
      }),
    )
    expect(primaryChartCapability(sensor, sensor.descriptor.capabilities)?.id).toBe('temp:measurement')
  })

  it('shows dates on long ranges', () => {
    const t0 = new Date(2026, 11, 12, 9, 30).getTime()
    const week = 7 * 24 * 3_600_000
    const ticks = timeTicks(t0, t0 + week, 5)
    expect(ticks.length).toBeGreaterThan(1)
    expect(new Date(ticks[0]).getHours()).toBe(0)
    expect(tickLabel(ticks[0], week)).not.toMatch(/:/)
    expect(tickLabel(new Date(2026, 11, 13, 0, 0).getTime(), 24 * 3_600_000)).not.toMatch(/:/)
    expect(tickLabel(new Date(2026, 11, 13, 6, 0).getTime(), 24 * 3_600_000)).toMatch(/06|6/)
  })
})
