import type { AutomationRule, DeviceMeta, EnergySummary, HistoryPoint, HomeConfig, HomeSettings, MqttTrafficEntry, Room, StateValue } from './types'

export class ApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message)
  }
}

async function call<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, {
    ...init,
    headers: { 'Content-Type': 'application/json', ...(init?.headers ?? {}) },
  })
  if (!res.ok) {
    let message = `${res.status} ${res.statusText}`
    try {
      message = errorMessage(await res.json()) ?? message
    } catch {
      /* not JSON */
    }
    throw new ApiError(message, res.status)
  }
  return res.status === 204 ? (undefined as T) : ((await res.json()) as T)
}

/** Reads `{ error }`, or ASP.NET problem details (`detail`, `title`, `errors`), from an error body. */
export function errorMessage(body: unknown): string | undefined {
  if (!body || typeof body !== 'object') return typeof body === 'string' && body ? body : undefined
  const b = body as { error?: unknown; detail?: unknown; title?: unknown; errors?: unknown }
  if (typeof b.error === 'string' && b.error) return b.error
  if (typeof b.detail === 'string' && b.detail) return b.detail
  if (b.errors && typeof b.errors === 'object') {
    const first = Object.values(b.errors as Record<string, unknown>).flat()[0]
    if (typeof first === 'string') return first
  }
  if (typeof b.title === 'string' && b.title) return b.title
  return undefined
}

const enc = encodeURIComponent
let inflightAutomations: Promise<AutomationRule[]> | undefined

export const api = {
  sendCommand: (deviceId: string, capability: string, value: StateValue) =>
    call<{ success: boolean }>(`/api/devices/${enc(deviceId)}/commands`, {
      method: 'POST',
      body: JSON.stringify({ capability, value }),
    }),
  home: () => call<HomeConfig>('/api/home'),
  saveSettings: (s: HomeSettings & { clearLocation?: boolean }) => call<HomeSettings>('/api/home/settings', { method: 'PUT', body: JSON.stringify(s) }),
  saveRoom: (room: Pick<Room, 'id' | 'name' | 'icon'> & { order?: number }) =>
    call<Room>(`/api/rooms/${enc(room.id)}`, { method: 'PUT', body: JSON.stringify(room) }),
  deleteRoom: (id: string) => call<void>(`/api/rooms/${enc(id)}`, { method: 'DELETE' }),
  updateDevice: (id: string, patch: Partial<Omit<DeviceMeta, 'componentNames'>> & { componentNames?: Record<string, string> }) =>
    call<DeviceMeta>(`/api/devices/${enc(id)}`, { method: 'PATCH', body: JSON.stringify(patch) }),
  /** Forgets a device the hub knows about (204; 404 if it is already gone). */
  deleteDevice: (id: string) => call<void>(`/api/devices/${enc(id)}`, { method: 'DELETE' }),
  history: (deviceId: string, capabilityId: string, hours: number, bucket?: number) =>
    call<{ points: HistoryPoint[] }>(
      `/api/history/${enc(deviceId)}/${enc(capabilityId)}?hours=${hours}${bucket ? `&bucket=${bucket}` : ''}`,
    ),
  mqttTraffic: (after = 0) => call<{ capacity: number; messages: MqttTrafficEntry[] }>(`/api/mqtt/traffic?after=${after}`),
  energy: (days = 7) => call<EnergySummary>(`/api/energy/summary?days=${days}`),
  /** Concurrent callers share one request. */
  automations: () => {
    inflightAutomations ??= call<AutomationRule[]>('/api/automations').finally(() => {
      inflightAutomations = undefined
    })
    return inflightAutomations
  },
  saveAutomation: (rule: AutomationRule) => {
    // lastRunAt and missingDevices are the hub's to report, not ours to send.
    const { lastRunAt: _l, missingDevices: _m, ...body } = rule
    return call<AutomationRule>(`/api/automations/${enc(rule.id)}`, { method: 'PUT', body: JSON.stringify(body) })
  },
  /** Automations that use a device ([] when the hub doesn't offer this yet). */
  deviceUsages: (id: string) =>
    call<{ id: string; name: string }[]>(`/api/devices/${enc(id)}/usages`).catch((e) => {
      if (e instanceof ApiError && (e.status === 404 || e.status === 405)) return []
      throw e
    }),
  deleteAutomation: (id: string) => call<void>(`/api/automations/${enc(id)}`, { method: 'DELETE' }),
}
