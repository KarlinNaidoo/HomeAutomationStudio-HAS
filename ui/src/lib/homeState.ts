import type { DeviceSnapshot, HomeConfig, HomeEvent, StateValue } from './types'

export interface ActivityEntry {
  id: number
  at: string
  text: string
  kind: 'command' | 'automation' | 'online' | 'offline' | 'discovered' | 'error'
  deviceId?: string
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
}

export const emptyConfig: HomeConfig = {
  rooms: [],
  devices: {},
  settings: { homeName: 'My Home', tariffPerKwh: 3.5, currency: 'ZAR', timeZone: 'Africa/Johannesburg' },
}

export const emptyHome: HomeState = { devices: {}, config: emptyConfig, activity: [], pending: {}, fresh: [] }

export type HomeAction =
  | HomeEvent
  | { type: 'config'; config: HomeConfig }
  | { type: 'optimistic'; deviceId: string; capabilityId: string; value: StateValue; now: number }
  | { type: 'expire_pending'; now: number; maxAgeMs: number }
  | { type: 'clear_pending'; deviceId: string; capabilityId: string }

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
      return {
        ...state,
        pending,
        devices: {
          ...state.devices,
          [event.deviceId]: { ...d, online: true, lastSeen: event.timestamp, state: { ...d.state, ...event.changes } },
        },
      }
    }
    case 'availability_changed': {
      const d = state.devices[event.deviceId]
      if (!d || d.online === event.online) return state
      return {
        ...state,
        devices: { ...state.devices, [event.deviceId]: { ...d, online: event.online } },
        activity: push(state.activity, {
          at: event.timestamp,
          text: `${displayName(state, event.deviceId)} went ${event.online ? 'online' : 'offline'}`,
          kind: event.online ? 'online' : 'offline',
          deviceId: event.deviceId,
        }),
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
          text: event.result.success
            ? `${name}: ${describeCapability(event.command.capabilityId)} changed${event.source.startsWith('automation:') ? ' by automation' : ''}`
            : `${name}: ${event.result.error ?? 'command failed'}`,
          kind: event.result.success ? 'command' : 'error',
          deviceId: event.command.deviceId,
        }),
      }
    }
    case 'automation_triggered':
      return {
        ...state,
        activity: push(state.activity, { at: event.timestamp, text: `Automation “${event.automationId}” ran`, kind: 'automation' }),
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

export function displayName(state: Pick<HomeState, 'devices' | 'config'>, deviceId: string): string {
  const custom = state.config.devices[deviceId]?.name
  if (custom) return custom
  const raw = state.devices[deviceId]?.descriptor.name
  return raw ? prettyName(raw) : deviceId
}

const ACRONYMS: Record<string, string> = { led: 'LED', rgb: 'RGB', rgbw: 'RGBW', pir: 'PIR', co2: 'CO2', pi: 'Pi', usb: 'USB', ir: 'IR', ac: 'AC', tv: 'TV' }

/**
 * Turns firmware-style names into readable ones: "led-strip" -> "LED strip",
 * "hallway_sensor" -> "Hallway sensor". Names that already look human are kept as they are.
 */
export function prettyName(raw: string): string {
  const trimmed = raw.trim()
  if (!/[-_]/.test(trimmed) && trimmed !== trimmed.toLowerCase()) return trimmed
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
