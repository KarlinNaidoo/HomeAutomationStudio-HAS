import type { DeviceSnapshot, HomeEvent } from './types'

export interface ActivityEntry {
  at: string
  text: string
  ok: boolean
}

export interface HomeState {
  devices: Record<string, DeviceSnapshot>
  activity: ActivityEntry[]
}

export const emptyHome: HomeState = { devices: {}, activity: [] }

const MAX_ACTIVITY = 50

/** Pure reducer: applies one live event to the client-side mirror of the hub. */
export function homeReducer(state: HomeState, event: HomeEvent): HomeState {
  switch (event.type) {
    case 'snapshot':
      return {
        ...state,
        devices: Object.fromEntries(event.devices.map((d) => [d.descriptor.id, d])),
      }
    case 'device_added': {
      const existing = state.devices[event.device.id]
      const keep = existing
        ? Object.fromEntries(
            Object.entries(existing.state).filter(([k]) => event.device.capabilities.some((c) => c.id === k)),
          )
        : {}
      return {
        ...state,
        devices: {
          ...state.devices,
          [event.device.id]: {
            descriptor: event.device,
            online: existing?.online ?? true,
            lastSeen: event.timestamp,
            state: keep,
          },
        },
      }
    }
    case 'device_removed': {
      if (!state.devices[event.deviceId]) return state
      const { [event.deviceId]: _removed, ...rest } = state.devices
      return { ...state, devices: rest }
    }
    case 'state_changed': {
      const d = state.devices[event.deviceId]
      if (!d) return state
      return {
        ...state,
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
        activity: pushActivity(state.activity, {
          at: event.timestamp,
          text: `${d.descriptor.name} is ${event.online ? 'online' : 'offline'}`,
          ok: event.online,
        }),
      }
    }
    case 'command_issued': {
      const name = state.devices[event.command.deviceId]?.descriptor.name ?? event.command.deviceId
      return {
        ...state,
        activity: pushActivity(state.activity, {
          at: event.timestamp,
          text: event.result.success
            ? `${name}: ${event.command.capabilityId} (${event.source})`
            : `${name}: ${event.result.error ?? 'failed'}`,
          ok: event.result.success,
        }),
      }
    }
    case 'automation_triggered':
      return {
        ...state,
        activity: pushActivity(state.activity, { at: event.timestamp, text: `Automation “${event.automationId}” ran`, ok: true }),
      }
    default:
      return state
  }
}

function pushActivity(list: ActivityEntry[], entry: ActivityEntry): ActivityEntry[] {
  return [entry, ...list].slice(0, MAX_ACTIVITY)
}

/** Groups a device's capabilities by component, preserving order. */
export function groupByComponent<T extends { component: string }>(caps: T[]): [string, T[]][] {
  const groups = new Map<string, T[]>()
  for (const c of caps) {
    const g = groups.get(c.component)
    if (g) g.push(c)
    else groups.set(c.component, [c])
  }
  return [...groups.entries()]
}
