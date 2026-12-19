import { afterEach, describe, expect, it } from 'vitest'
import { capabilityNames, deviceSummary, staleHint } from './devices'
import { formatDateTime, formatDay, formatLongDate, formatTemperature, formatTime, monthlyEstimateKwh, parseDecimal, setTimeZone, zoneOffsetMs } from './format'
import { BURST_MS, emptyHome, homeReducer, type HomeState } from './homeState'
import { roomNameProblem } from './rooms'
import { daysPhrase, describeSchedule, formatDelay, parseTime } from './schedule'
import type { AutomationRule, Capability, DeviceDescriptor, DeviceSnapshot } from './types'
import { tickLabel, timeTicks } from '../components/charts/LineChart'
import { switchLabel } from '../components/DeviceDrawer'
import { describeAction, describeMatch, describeRule, findGeyser, geyserTimer, missingDeviceIds, ruleProblem } from '../pages/AutomationsPage'

const ts = '2026-12-19T06:12:05Z'
const desc = (id: string, name: string, capabilities: Capability[], metadata: Record<string, string> = {}): DeviceDescriptor => ({
  id,
  name,
  adapterId: 'mqtt',
  capabilities,
  metadata,
})
const snap = (d: DeviceDescriptor, state: DeviceSnapshot['state'] = {}, extra: Partial<DeviceSnapshot> = {}): DeviceSnapshot => ({
  descriptor: d,
  online: true,
  lastSeen: ts,
  state,
  ...extra,
})
const home = (devices: DeviceSnapshot[]): HomeState => homeReducer(emptyHome, { type: 'snapshot', devices })

const door: Capability = { id: 'front_door:binary_state', kind: 'binary_state', component: 'front_door', writable: false, deviceClass: 'door' }
const led: Capability = { id: 'status_led:on_off', kind: 'on_off', component: 'status_led', writable: true }
const motion: Capability = { id: 'pir:binary_state', kind: 'binary_state', component: 'pir', writable: false, deviceClass: 'motion' }
const relay: Capability = { id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }
const bri: Capability = { id: 'light:brightness', kind: 'brightness', component: 'light', writable: true }

afterEach(() => setTimeZone(undefined))

describe('dates and times in the hub time zone (en-ZA, 24 h)', () => {
  it('formats times, days and long dates', () => {
    setTimeZone('Africa/Johannesburg')
    expect(formatTime(ts)).toBe('08:12')
    expect(formatTime(ts, true)).toBe('08:12:05')
    expect(formatDay(ts)).toBe('Sat 19 Dec')
    expect(formatDateTime(ts)).toBe('Sat 19 Dec 08:12')
    expect(formatLongDate(ts)).toBe('Saturday 19 December')
    // Calendar dates stay on their day whatever the zone.
    setTimeZone('America/Los_Angeles')
    expect(formatDay('2026-12-19')).toBe('Sat 19 Dec')
    expect(formatTime(ts)).toBe('22:12')
  })

  it('puts chart ticks on round hours in the hub zone', () => {
    setTimeZone('Africa/Johannesburg')
    expect(zoneOffsetMs(Date.parse(ts))).toBe(2 * 3_600_000)
    const t0 = Date.parse('2026-12-18T22:30:00Z') // 00:30 SAST
    const ticks = timeTicks(t0, t0 + 6 * 3_600_000, 6)
    expect(formatTime(ticks[0])).toBe('01:00')
    expect(tickLabel(ticks[0], 6 * 3_600_000)).toBe('01:00')
    expect(tickLabel(Date.parse('2026-12-18T22:00:00Z'), 24 * 3_600_000)).toBe('Sat 19')
  })

  it('ignores unknown zones', () => {
    setTimeZone('Mars/Olympus')
    expect(formatTime(ts)).toMatch(/^\d\d:\d\d$/)
  })
})

describe('numbers', () => {
  it('reads a decimal comma or point', () => {
    expect(parseDecimal('3,5')).toBe(3.5)
    expect(parseDecimal('3.50')).toBe(3.5)
    expect(parseDecimal('1 234,5')).toBe(1234.5)
    expect(parseDecimal('-26,2')).toBe(-26.2)
    expect(parseDecimal('abc')).toBeNaN()
    expect(parseDecimal('')).toBeNaN()
  })

  it('shows temperatures with one decimal', () => {
    expect(formatTemperature(21)).toBe('21,0')
    expect(formatTemperature(47.36)).toBe('47,4')
  })

  it('counts zero-use days in the monthly estimate', () => {
    expect(monthlyEstimateKwh([['a', 0], ['b', 6]])).toBeCloseTo(90)
  })
})

describe('schedules', () => {
  it('phrases days and times', () => {
    expect(daysPhrase([])).toBe('Every day')
    expect(daysPhrase([0, 1, 2, 3, 4, 5, 6])).toBe('Every day')
    expect(daysPhrase([5, 1, 2, 3, 4])).toBe('Every weekday')
    expect(daysPhrase([6, 0])).toBe('Weekends')
    expect(daysPhrase([3])).toBe('Every Wednesday')
    expect(daysPhrase([1, 3, 5])).toBe('Mon, Wed and Fri')
    expect(describeSchedule({ deviceId: '', capabilityId: '', time: '04:00', days: [1, 2, 3, 4, 5] })).toBe('Every weekday at 04:00')
    expect(describeSchedule({ deviceId: '', capabilityId: '', sun: 'sunset', offsetMinutes: -30 })).toBe('Every day 30 min before sunset')
    expect(describeSchedule({ deviceId: '', capabilityId: '', sun: 'sunrise', offsetMinutes: 0, days: [0, 6] })).toBe('Weekends at sunrise')
  })

  it('parses 24 h times', () => {
    expect(parseTime('4:00')).toBe('04:00')
    expect(parseTime('0400')).toBe('04:00')
    expect(parseTime('18.30')).toBe('18:30')
    expect(parseTime('24:00')).toBeUndefined()
    expect(parseTime('7pm')).toBeUndefined()
    expect(formatDelay(7_200_000)).toBe('2 h')
    expect(formatDelay(5_400_000)).toBe('1 h 30 min')
    expect(formatDelay(5000)).toBe('5s')
  })

  it('offers a geyser timer that reads as one sentence', () => {
    const h = home([snap(desc('tasmota:geyser', 'Geyser', [relay]))])
    const g = findGeyser(h)!
    expect(g).toEqual({ deviceId: 'tasmota:geyser', capabilityId: 'relay:on_off' })
    const [on, off] = geyserTimer(g.deviceId, g.capabilityId, ['geyser-timer-on'])
    expect(on).toMatchObject({ id: 'geyser-timer-on-2', name: 'Geyser timer: on' })
    expect(off).toMatchObject({ id: 'geyser-timer-off', name: 'Geyser timer: off' })
    expect(describeRule(h, on)).toBe('Every weekday at 04:00, turn on Geyser')
    expect(describeRule(h, off)).toBe('Every weekday at 06:00, turn off Geyser')
    expect(ruleProblem(on, h)).toBeUndefined()
    expect(ruleProblem(off, h)).toBeUndefined()
    expect(findGeyser(home([snap(desc('tasmota:lamp', 'Lamp', [relay]))]))).toBeUndefined()
  })
})

describe('automation validation and wording', () => {
  const sensor = snap(desc('mqtt:hall', 'Hallway Sensor', [door, motion], { 'name.front_door': 'Front Door' }), { [door.id]: false, [motion.id]: false })
  const lamp = snap(desc('mqtt:lamp', 'Lamp', [relay, bri]), { [relay.id]: false })
  const h = home([sensor, lamp])
  const base: AutomationRule = {
    id: 'r',
    name: 'Night',
    enabled: true,
    trigger: { deviceId: 'mqtt:hall', capabilityId: door.id, equalTo: true },
    conditions: [],
    actions: [{ deviceId: 'mqtt:lamp', capabilityId: relay.id, value: true }],
    cooldownMs: 0,
  }

  it('checks delays, values and schedule fields', () => {
    expect(ruleProblem(base, h)).toBeUndefined()
    expect(ruleProblem({ ...base, actions: [{ ...base.actions[0], delayMs: 25 * 3_600_000 }] }, h)).toMatch(/at most 24 hours/)
    expect(ruleProblem({ ...base, actions: [{ ...base.actions[0], delayMs: -1000 }] }, h)).toMatch(/negative/)
    expect(ruleProblem({ ...base, actions: [{ deviceId: 'mqtt:lamp', capabilityId: bri.id, value: 150 }] }, h)).toMatch(/between 0% and 100%/)
    expect(ruleProblem({ ...base, actions: [{ deviceId: 'mqtt:lamp', capabilityId: bri.id, value: 'x' }] }, h)).toMatch(/number/)
    expect(ruleProblem({ ...base, trigger: { deviceId: '', capabilityId: '', time: '25:00' } }, h)).toMatch(/24 h/)
    expect(ruleProblem({ ...base, trigger: { deviceId: '', capabilityId: '', sun: 'sunset' } }, h)).toMatch(/location/)
    const located = homeReducer(h, { type: 'config', config: { ...h.config, settings: { ...h.config.settings, latitude: -26.2, longitude: 28 } } })
    expect(ruleProblem({ ...base, trigger: { deviceId: '', capabilityId: '', sun: 'sunset', offsetMinutes: 30 } }, located)).toBeUndefined()
  })

  it('keeps proper names and says "is" for conditions', () => {
    expect(describeMatch(h, base.trigger)).toBe('Hallway Sensor Front Door becomes Open')
    expect(describeMatch(h, base.trigger, 'condition')).toBe('Hallway Sensor Front Door is Open')
    expect(describeMatch(h, { deviceId: 'mqtt:lamp', capabilityId: bri.id, above: 50 }, 'condition')).toBe('Lamp light brightness is above 50')
  })

  it('names missing devices instead of showing ids', () => {
    const rule: AutomationRule = { ...base, actions: [{ deviceId: 'mqtt:gone', capabilityId: 'relay:on_off', value: true }], missingDevices: ['mqtt:gone'] }
    expect(missingDeviceIds(h, rule)).toEqual(['mqtt:gone'])
    expect(describeAction(h, rule.actions[0], ['mqtt:gone'])).toBe('change Missing device')
    expect(describeRule(h, rule, ['mqtt:gone'])).not.toContain('mqtt:gone')
  })
})

describe('activity', () => {
  it('logs doors and motion, and switches changed outside the app (not command echoes)', () => {
    const sensor = snap(desc('mqtt:hall', 'Hallway Sensor', [door, motion], { 'name.front_door': 'Front Door' }), { [door.id]: false, [motion.id]: false })
    const lamp = snap(desc('mqtt:lamp', 'Lamp', [relay]), { [relay.id]: false })
    let s = home([sensor, lamp])
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:hall', changes: { [door.id]: true }, timestamp: ts })
    expect(s.activity[0]).toMatchObject({ kind: 'sensor', text: 'Hallway Sensor: Front Door opened' })
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:hall', changes: { [motion.id]: true }, timestamp: ts })
    expect(s.activity[0].text).toBe('Hallway Sensor: PIR motion detected')
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:hall', changes: { [motion.id]: true }, timestamp: ts })
    expect(s.activity).toHaveLength(2) // unchanged value: nothing new
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:lamp', changes: { [relay.id]: true }, timestamp: ts })
    expect(s.activity[0].text).toBe('Lamp: turned on')
    s = homeReducer(s, { type: 'command_issued', command: { deviceId: 'mqtt:lamp', capabilityId: relay.id, value: false }, result: { success: true }, source: 'api', timestamp: ts })
    s = homeReducer(s, { type: 'state_changed', deviceId: 'mqtt:lamp', changes: { [relay.id]: false }, timestamp: ts })
    expect(s.activity[0].kind).toBe('command')
  })

  it('folds a burst of offline/online events into one row', () => {
    const devices = Array.from({ length: 26 }, (_, i) => snap(desc(`mqtt:d${i}`, `Device ${i}`, [relay])))
    let s = home(devices)
    const t = (ms: number) => new Date(Date.parse(ts) + ms).toISOString()
    devices.forEach((d, i) => (s = homeReducer(s, { type: 'availability_changed', deviceId: d.descriptor.id, online: false, timestamp: t(i * 50) })))
    expect(s.activity).toHaveLength(1)
    expect(s.activity[0].text).toBe('26 devices went offline')
    devices.forEach((d, i) => (s = homeReducer(s, { type: 'availability_changed', deviceId: d.descriptor.id, online: true, timestamp: t(2000 + i * 50) })))
    expect(s.activity).toHaveLength(1)
    expect(s.activity[0]).toMatchObject({ text: '26 devices went offline and came back', kind: 'online' })
    // Much later: a new row.
    s = homeReducer(s, { type: 'availability_changed', deviceId: 'mqtt:d1', online: false, timestamp: t(10_000 + BURST_MS) })
    expect(s.activity[0].text).toBe('Device 1 went offline')
    expect(s.activity).toHaveLength(2)
  })

  it('records when an automation last ran', () => {
    let s = homeReducer(emptyHome, { type: 'automations', rules: [{ id: 'a', name: 'A', enabled: true, trigger: { deviceId: '', capabilityId: '', time: '04:00' }, conditions: [], actions: [], cooldownMs: 0, lastRunAt: null }] })
    s = homeReducer(s, { type: 'automation_triggered', automationId: 'a', triggerDeviceId: 'schedule', timestamp: ts })
    expect(s.automations?.[0].lastRunAt).toBe(ts)
    expect(s.automationNames).toEqual({ a: 'A' })
  })
})

describe('device status', () => {
  it('leads with a sensor’s state even when the board has a switch', () => {
    const d = snap(desc('mqtt:door', 'Door sensor', [door, led]), { [door.id]: true, [led.id]: false })
    expect(deviceSummary(home([d]), d)).toBe('Front door: Open')
    const plain = snap(desc('mqtt:pir', 'Hall PIR', [{ ...motion, component: 'motion' }]), { [motion.id]: true })
    expect(deviceSummary(home([plain]), plain)).toBe('Motion: Detected')
  })

  it('labels readings of the same kind', () => {
    const temp = (component: string): Capability => ({ id: `${component}:measurement`, kind: 'measurement', component, writable: false, unit: '°C', deviceClass: 'temperature' })
    const d = snap(desc('mqtt:geyser', 'Geyser probe', [temp('air_temperature'), temp('pipe_temperature')]), {
      'air_temperature:measurement': 21.6,
      'pipe_temperature:measurement': 47.36,
    })
    expect(deviceSummary(home([d]), d)).toBe('Air 21,6° · Pipe 47,4°')
  })

  it('tracks stale flips from the socket without logging them', () => {
    const d = snap(desc('mqtt:x', 'X', [relay]))
    let s = home([d])
    s = homeReducer(s, { type: 'availability_changed', deviceId: 'mqtt:x', online: true, stale: true, timestamp: ts })
    expect(s.devices['mqtt:x'].stale).toBe(true)
    expect(s.activity).toHaveLength(0)
    s = homeReducer(s, { type: 'availability_changed', deviceId: 'mqtt:x', online: true, stale: false, timestamp: ts })
    expect(s.devices['mqtt:x'].stale).toBe(false)
    expect(s.activity).toHaveLength(0)
  })

  it('says how long a stale device has been quiet', () => {
    const d = snap(desc('mqtt:x', 'X', [relay]), {}, { stale: true, lastSeen: '2026-12-19T06:00:00Z' })
    expect(staleHint(d, Date.parse('2026-12-19T06:12:30Z'))).toBe('Not heard from in 12 min')
    expect(staleHint({ ...d, stale: false })).toBeUndefined()
  })

  it('gives chart values friendly, unique names', () => {
    const caps: Capability[] = [
      { id: 'uptime:measurement', kind: 'measurement', component: 'uptime', writable: false, unit: 's', deviceClass: 'duration' },
      { id: 'illuminance:measurement', kind: 'measurement', component: 'illuminance', writable: false, unit: 'lx', deviceClass: 'illuminance' },
      { id: 'lounge_presence:binary_state', kind: 'binary_state', component: 'lounge_presence', writable: false, deviceClass: 'presence' },
      { id: 'presence2:binary_state', kind: 'binary_state', component: 'presence2', writable: false, deviceClass: 'occupancy' },
    ]
    const d = snap(desc('mqtt:l', 'Lounge sensor', caps, { 'name.presence2': 'Lounge Presence' }))
    const names = capabilityNames(home([d]), d, caps)
    expect(names.get('uptime:measurement')).toBe('Uptime')
    expect(names.get('illuminance:measurement')).toBe('Light level')
    expect(names.get('lounge_presence:binary_state')).toBe('Lounge presence')
    expect(names.get('presence2:binary_state')).toBe('Lounge presence occupancy')
  })

  it('names drawer switches after the device', () => {
    expect(switchLabel('Kitchen Strip', 'Light')).toBe('Kitchen Strip power')
    expect(switchLabel('Kitchen Strip', 'Fan')).toBe('Kitchen Strip Fan power')
  })
})

describe('rooms', () => {
  it('refuses long and duplicate names', () => {
    const rooms = [{ id: 'kitchen', name: 'Kitchen' }]
    expect(roomNameProblem(rooms, 'kitchen ')).toMatch(/already/)
    expect(roomNameProblem(rooms, 'Kitchen', 'kitchen')).toBeUndefined()
    expect(roomNameProblem(rooms, 'x'.repeat(61))).toMatch(/60/)
    expect(roomNameProblem(rooms, 'Study')).toBeUndefined()
  })
})
