import type { AutomationRule, Capability, DeviceSnapshot, HomeConfig, HomeEvent, StateValue } from './types'

export interface ActivityEntry {
  id: number
  at: string
  text: string
  kind: 'command' | 'automation' | 'online' | 'offline' | 'discovered' | 'error' | 'sensor' | 'state'
  deviceId?: string
  capabilityId?: string
  /** A burst of devices dropping off and/or coming back, folded into one row. */
  availability?: { offline: string[]; online: string[]; lastAt: string }
  /** For automation runs: resolved to the automation's current name when shown. */
  automationId?: string
}

/** A command the user just sent, shown immediately until the device confirms or it times out. */
export interface PendingValue {
  value: StateValue
  since: number
}

export interface HomeState {
  devices: Record<string, DeviceSnapshot>
  config: HomeConfig
  activity: ActivityEntry[]
  pending: Record<string, PendingValue>
  /** Ids of devices discovered while the app was open (drives the "new device" tray). */
  fresh: string[]
  /** Automation id -> name, so the activity feed can say which automation ran. */
  automationNames: Record<string, string>
  /** The hub's automations; undefined until first loaded. */
  automations?: AutomationRule[]
}

export const emptyConfig: HomeConfig = {
  rooms: [],
  devices: {},
  settings: { homeName: 'My Home', tariffPerKwh: 3.5, currency: 'ZAR', timeZone: 'Africa/Johannesburg' },
}

export const emptyHome: HomeState = { devices: {}, config: emptyConfig, activity: [], pending: {}, fresh: [], automationNames: {} }

export type HomeAction =
  | HomeEvent
  | { type: 'config'; config: HomeConfig }
  | { type: 'optimistic'; deviceId: string; capabilityId: string; value: StateValue; now: number }
  | { type: 'expire_pending'; now: number; maxAgeMs: number }
  | { type: 'clear_pending'; deviceId: string; capabilityId: string }
  | { type: 'automation_names'; names: Record<string, string> }
  | { type: 'automations'; rules: AutomationRule[] }

/** Icon for each kind of activity row. */
export const ACTIVITY_ICON: Record<ActivityEntry['kind'], string> = {
  command: 'power',
  automation: 'flow',
  online: 'wifi',
  offline: 'alert',
  discovered: 'sparkle',
  error: 'alert',
  sensor: 'motion',
  state: 'power',
}

const MAX_ACTIVITY = 100
let activitySeq = 0

const pendingKey = (deviceId: string, capabilityId: string) => `${deviceId}|${capabilityId}`

/** Pure reducer mirroring the hub on the client. */
export function homeReducer(state: HomeState, event: HomeAction): HomeState {
  switch (event.type) {
    case 'snapshot':
      return {
        ...state,
        devices: Object.fromEntries(event.devices.map((d) => [d.descriptor.id, d])),
        pending: {},
      }
    case 'config':
      return { ...state, config: event.config }
    case 'device_added': {
      const existing = state.devices[event.device.id]
      const keep = existing
        ? Object.fromEntries(Object.entries(existing.state).filter(([k]) => event.device.capabilities.some((c) => c.id === k)))
        : {}
      const isNew = !existing
      return {
        ...state,
        devices: {
          ...state.devices,
          [event.device.id]: { descriptor: event.device, online: existing?.online ?? true, lastSeen: event.timestamp, state: keep },
        },
        fresh: isNew && !state.fresh.includes(event.device.id) ? [...state.fresh, event.device.id] : state.fresh,
        activity: isNew
          ? push(state.activity, { at: event.timestamp, text: `New device found: ${event.device.name}`, kind: 'discovered', deviceId: event.device.id })
          : state.activity,
      }
    }
    case 'device_removed': {
      if (!state.devices[event.deviceId]) return state
      const { [event.deviceId]: _removed, ...rest } = state.devices
      return { ...state, devices: rest, fresh: state.fresh.filter((f) => f !== event.deviceId) }
    }
    case 'state_changed': {
      const d = state.devices[event.deviceId]
      if (!d) return state
      let pending = state.pending
      for (const k of Object.keys(event.changes)) {
        const key = pendingKey(event.deviceId, k)
        if (key in pending) {
          const { [key]: _done, ...rest } = pending
          pending = rest
        }
      }
      let activity = state.activity
      for (const [capId, value] of Object.entries(event.changes)) {
        if (d.state[capId] === value || !(capId in d.state)) continue
        const cap = d.descriptor.capabilities.find((c) => c.id === capId)
        const entry = cap && stateChangeEntry(state, d, cap, value, event.timestamp, activity)
        if (entry) activity = push(activity, entry)
      }
      return {
        ...state,
        pending,
        activity,
        devices: {
          ...state.devices,
          [event.deviceId]: { ...d, online: true, stale: false, lastSeen: event.timestamp, state: { ...d.state, ...event.changes } },
        },
      }
    }
    case 'availability_changed': {
      const d = state.devices[event.deviceId]
      if (!d) return state
      const stale = event.stale ?? (event.online ? d.stale : false)
      // A stale flip alone changes the hint, not the activity log.
      if (d.online === event.online) return stale === d.stale ? state : { ...state, devices: { ...state.devices, [event.deviceId]: { ...d, stale } } }
      return {
        ...state,
        devices: { ...state.devices, [event.deviceId]: { ...d, online: event.online, stale } },
        activity: availabilityActivity(state, event.deviceId, event.online, event.timestamp),
      }
    }
    case 'command_issued': {
      const name = displayName(state, event.command.deviceId)
      let pending = state.pending
      if (!event.result.success) {
        const { [pendingKey(event.command.deviceId, event.command.capabilityId)]: _failed, ...rest } = pending
        pending = rest
      }
      return {
        ...state,
        pending,
        activity: push(state.activity, {
          at: event.timestamp,
          capabilityId: event.command.capabilityId,
          text: event.result.success
            ? `${name}: ${describeCommand(state, event.command.deviceId, event.command.capabilityId, event.command.value)}${event.source.startsWith('automation:') ? ' by automation' : ''}`
            : `${name}: ${event.result.error ?? 'command failed'}`,
          kind: event.result.success ? 'command' : 'error',
          deviceId: event.command.deviceId,
        }),
      }
    }
    case 'automation_triggered':
      return {
        ...state,
        automations: state.automations?.map((r) => (r.id === event.automationId ? { ...r, lastRunAt: event.timestamp } : r)),
        activity: push(state.activity, {
          at: event.timestamp,
          text: automationRanText(state.automationNames[event.automationId] ?? event.automationId),
          kind: 'automation',
          automationId: event.automationId,
        }),
      }
    case 'automation_names':
      return { ...state, automationNames: event.names }
    case 'automations':
      return {
        ...state,
        automations: event.rules,
        automationNames: Object.fromEntries(event.rules.map((r) => [r.id, r.name || r.id])),
      }
    case 'optimistic':
      return { ...state, pending: { ...state.pending, [pendingKey(event.deviceId, event.capabilityId)]: { value: event.value, since: event.now } } }
    case 'clear_pending': {
      const key = pendingKey(event.deviceId, event.capabilityId)
      if (!(key in state.pending)) return state
      const { [key]: _gone, ...rest } = state.pending
      return { ...state, pending: rest }
    }
    case 'expire_pending': {
      const entries = Object.entries(state.pending).filter(([, p]) => event.now - p.since < event.maxAgeMs)
      if (entries.length === Object.keys(state.pending).length) return state
      return { ...state, pending: Object.fromEntries(entries) }
    }
    default:
      return state
  }
}

function push(list: ActivityEntry[], entry: Omit<ActivityEntry, 'id'>): ActivityEntry[] {
  return [{ ...entry, id: ++activitySeq }, ...list].slice(0, MAX_ACTIVITY)
}

/** Offline/online events this close together (ms) are one burst (a broker restart, a Wi-Fi blip). */
export const BURST_MS = 5000
/** A switch change this soon after a command for it is that command's echo, already logged. */
const ECHO_MS = 5000

const ms = (iso: string) => new Date(iso).getTime()

/** Logs a device going offline/online, folding bursts across many devices into one row. */
function availabilityActivity(state: HomeState, deviceId: string, online: boolean, at: string): ActivityEntry[] {
  const list = state.activity
  const idx = list
    .slice(0, 8)
    .findIndex((e) => (e.kind === 'online' || e.kind === 'offline') && Math.abs(ms(at) - ms(e.availability?.lastAt ?? e.at)) <= BURST_MS)
  const prev = idx >= 0 ? list[idx] : undefined
  const base =
    prev?.availability ??
    (prev?.deviceId
      ? { offline: prev.kind === 'offline' ? [prev.deviceId] : [], online: prev.kind === 'online' ? [prev.deviceId] : [], lastAt: prev.at }
      : undefined)
  const single = (id: string, on: boolean) => `${displayName(state, id)} went ${on ? 'online' : 'offline'}`
  if (!prev || !base) return push(list, { at, text: single(deviceId, online), kind: online ? 'online' : 'offline', deviceId })
  const add = (ids: string[]) => (ids.includes(deviceId) ? ids : [...ids, deviceId])
  const availability = { offline: online ? base.offline : add(base.offline), online: online ? add(base.online) : base.online, lastAt: at }
  const devices = new Set([...availability.offline, ...availability.online])
  const isUp = (id: string) => (id === deviceId ? online : state.devices[id]?.online !== false)
  const merged: ActivityEntry = {
    ...prev,
    availability,
    kind: [...devices].some((id) => !isUp(id)) ? 'offline' : 'online',
    deviceId: devices.size === 1 ? deviceId : undefined,
    text: devices.size === 1 ? single(deviceId, online) : burstText(availability),
  }
  return [merged, ...list.filter((_, i) => i !== idx)]
}

/** "26 devices went offline and came back", "3 devices went offline", "2 devices came online". */
export function burstText(a: { offline: string[]; online: string[] }): string {
  const off = a.offline.length
  const back = a.offline.filter((id) => a.online.includes(id)).length
  const onlyOn = a.online.filter((id) => !a.offline.includes(id)).length
  const n = (k: number) => `${k} ${k === 1 ? 'device' : 'devices'}`
  const parts: string[] = []
  if (off > 0) parts.push(back === off ? `${n(off)} went offline and came back` : back > 0 ? `${n(off)} went offline, ${back} came back` : `${n(off)} went offline`)
  if (onlyOn > 0) parts.push(`${n(onlyOn)} came online`)
  return parts.join('; ')
}

const OPEN_CLASSES = new Set(['door', 'window', 'garage_door', 'opening'])
const PRESENCE_CLASSES = new Set(['motion', 'occupancy', 'presence', 'moving'])

/** Readable name of one part of a device ("Front door"), or undefined when it just repeats the device name. */
function partName(state: Pick<HomeState, 'config' | 'devices'>, d: DeviceSnapshot, cap: Capability): string | undefined {
  const id = d.descriptor.id
  const raw = state.config.devices[id]?.componentNames?.[cap.component] ?? d.descriptor.metadata?.[`name.${cap.component}`] ?? cap.component
  const label = isRawId(raw) ? prettyName(raw) : raw
  const n = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim()
  // A single switch called "relay" or "light" is just the device itself.
  const generic = ['relay', 'light', 'switch', 'power', 'output', 'binary sensor'].includes(n(label))
  const sameKind = d.descriptor.capabilities.filter((c) => c.kind === cap.kind).length
  if (generic && sameKind === 1) return undefined
  return n(label) && !n(displayName(state, id)).includes(n(label)) ? label : undefined
}

/** Activity rows for sensor changes (door opened, motion detected) and switches changed outside the app. */
function stateChangeEntry(
  state: HomeState,
  d: DeviceSnapshot,
  cap: Capability,
  value: StateValue,
  at: string,
  activity: ActivityEntry[],
): Omit<ActivityEntry, 'id'> | undefined {
  const id = d.descriptor.id
  const name = displayName(state, id)
  if (cap.kind === 'binary_state' && typeof value === 'boolean') {
    const dc = cap.deviceClass ?? ''
    if (dc === 'connectivity' || dc === 'problem' || dc === 'update') return undefined
    const part = partName(state, d, cap)
    let what: string
    if (OPEN_CLASSES.has(dc)) what = `${part ?? prettify(dc)} ${value ? 'opened' : 'closed'}`
    else if (PRESENCE_CLASSES.has(dc)) {
      const subject = part ? (/motion|presence|occupancy/i.test(part) ? part : `${part} motion`) : dc === 'motion' ? 'Motion' : prettify(dc)
      what = `${subject} ${value ? 'detected' : 'cleared'}`
    } else what = `${part ?? (dc ? prettify(dc) : 'Sensor')} ${value ? 'on' : 'off'}`
    return { at, text: `${name}: ${what}`, kind: 'sensor', deviceId: id, capabilityId: cap.id }
  }
  if (cap.kind === 'on_off' && typeof value === 'boolean') {
    const echo = activity
      .slice(0, 20)
      .some((e) => e.kind === 'command' && e.deviceId === id && e.capabilityId === cap.id && Math.abs(ms(at) - ms(e.at)) <= ECHO_MS)
    if (echo) return undefined
    const part = partName(state, d, cap)
    return { at, text: `${name}: ${part ? `${part} ` : ''}turned ${value ? 'on' : 'off'}`, kind: 'state', deviceId: id, capabilityId: cap.id }
  }
  return undefined
}

export function displayName(state: Pick<HomeState, 'devices' | 'config'>, deviceId: string): string {
  const custom = state.config.devices[deviceId]?.name
  if (custom) return custom
  const raw = state.devices[deviceId]?.descriptor.name
  return raw ? prettyName(raw) : deviceId
}

const automationRanText = (name: string) => `Automation “${name}” ran`

/** Text for an activity entry, using the automation's current name when it is known. */
export function activityText(state: Pick<HomeState, 'automationNames'>, entry: ActivityEntry): string {
  if (entry.kind === 'automation' && entry.automationId) {
    const name = state.automationNames[entry.automationId]
    if (name) return automationRanText(name)
  }
  return entry.text
}

/** "Light turned on", "Brightness set to 40%", or "Light changed" when the value is unknown. */
export function describeCommand(state: Pick<HomeState, 'devices'>, deviceId: string, capabilityId: string, value: StateValue | undefined): string {
  const [component, kind] = capabilityId.split(':')
  const cap = state.devices[deviceId]?.descriptor.capabilities.find((c) => c.id === capabilityId)
  const comp = prettify(component)
  if ((cap?.kind ?? kind) === 'on_off' && typeof value === 'boolean') return `${comp} turned ${value ? 'on' : 'off'}`
  if (value === undefined || value === null) return `${describeCapability(capabilityId)} changed`
  const label = describeCapability(capabilityId)
  const shown = (cap?.kind ?? kind) === 'brightness' && typeof value === 'number' ? `${Math.round(value)}%` : String(value)
  return `${label} set to ${shown}`
}

const ACRONYMS: Record<string, string> = { led: 'LED', rgb: 'RGB', rgbw: 'RGBW', pir: 'PIR', co2: 'CO2', pi: 'Pi', usb: 'USB', ir: 'IR', ac: 'AC', tv: 'TV' }

/** A firmware id rather than a name: all lowercase, no spaces ("led-strip", "hallway_sensor", "garage"). */
export function isRawId(name: string): boolean {
  return /^[a-z0-9]+(?:[-_.]+[a-z0-9]+)*$/.test(name.trim())
}

/**
 * Turns firmware-style ids into readable names: "led-strip" -> "LED strip",
 * "hallway_sensor" -> "Hallway sensor". Anything else is the device's own name and is kept as given
 * ("CUST-Desk Strip", "QA-fwmismatch").
 */
export function prettyName(raw: string): string {
  const trimmed = raw.trim()
  if (!isRawId(trimmed)) return trimmed
  const words = trimmed.replace(/[-_]+/g, ' ').split(/\s+/).filter(Boolean)
  if (words.length === 0) return raw
  return words
    .map((w, i) => {
      const lw = w.toLowerCase()
      if (ACRONYMS[lw]) return ACRONYMS[lw]
      return i === 0 ? lw.charAt(0).toUpperCase() + lw.slice(1) : lw
    })
    .join(' ')
}

/** The value to show: a pending (just-sent) value wins over the last confirmed one. */
export function effectiveValue(state: Pick<HomeState, 'devices' | 'pending'>, deviceId: string, capabilityId: string): StateValue | undefined {
  const p = state.pending[pendingKey(deviceId, capabilityId)]
  if (p) return p.value
  return state.devices[deviceId]?.state[capabilityId]
}

export function isPending(state: Pick<HomeState, 'pending'>, deviceId: string, capabilityId: string): boolean {
  return pendingKey(deviceId, capabilityId) in state.pending
}

export function describeCapability(capabilityId: string): string {
  const [component, kind] = capabilityId.split(':')
  const k: Record<string, string> = {
    on_off: 'power',
    brightness: 'brightness',
    color_rgb: 'colour',
    color_temp: 'white tone',
    effect: 'effect',
    measurement: '',
    binary_state: '',
  }
  const label = k[kind] ?? kind
  return label ? `${prettify(component)} ${label}` : prettify(component)
}

export function prettify(component: string): string {
  const s = component.replace(/[_-]+/g, ' ').trim()
  return s.charAt(0).toUpperCase() + s.slice(1)
}

/** Groups capabilities by component, preserving order. */
export function groupByComponent<T extends { component: string }>(caps: T[]): [string, T[]][] {
  const groups = new Map<string, T[]>()
  for (const c of caps) {
    const g = groups.get(c.component)
    if (g) g.push(c)
    else groups.set(c.component, [c])
  }
  return [...groups.entries()]
}
