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
      const body = await res.json()
      message = body.error ?? message
    } catch {
      /* not JSON */
    }
    throw new ApiError(message, res.status)
  }
  return res.status === 204 ? (undefined as T) : ((await res.json()) as T)
}

const enc = encodeURIComponent

export const api = {
  sendCommand: (deviceId: string, capability: string, value: StateValue) =>
    call<{ success: boolean }>(`/api/devices/${enc(deviceId)}/commands`, {
      method: 'POST',
      body: JSON.stringify({ capability, value }),
    }),
  home: () => call<HomeConfig>('/api/home'),
  saveSettings: (s: HomeSettings) => call<HomeSettings>('/api/home/settings', { method: 'PUT', body: JSON.stringify(s) }),
  saveRoom: (room: Pick<Room, 'id' | 'name' | 'icon'> & { order?: number }) =>
    call<Room>(`/api/rooms/${enc(room.id)}`, { method: 'PUT', body: JSON.stringify(room) }),
  deleteRoom: (id: string) => call<void>(`/api/rooms/${enc(id)}`, { method: 'DELETE' }),
  updateDevice: (id: string, patch: Partial<Omit<DeviceMeta, 'componentNames'>> & { componentNames?: Record<string, string> }) =>
    call<DeviceMeta>(`/api/devices/${enc(id)}`, { method: 'PATCH', body: JSON.stringify(patch) }),
  history: (deviceId: string, capabilityId: string, hours: number, bucket?: number) =>
    call<{ points: HistoryPoint[] }>(
      `/api/history/${enc(deviceId)}/${enc(capabilityId)}?hours=${hours}${bucket ? `&bucket=${bucket}` : ''}`,
    ),
  mqttTraffic: (after = 0) => call<{ capacity: number; messages: MqttTrafficEntry[] }>(`/api/mqtt/traffic?after=${after}`),
  energy: (days = 7) => call<EnergySummary>(`/api/energy/summary?days=${days}`),
  automations: () => call<AutomationRule[]>('/api/automations'),
  saveAutomation: (rule: AutomationRule) =>
    call<AutomationRule>(`/api/automations/${enc(rule.id)}`, { method: 'PUT', body: JSON.stringify(rule) }),
  deleteAutomation: (id: string) => call<void>(`/api/automations/${enc(id)}`, { method: 'DELETE' }),
}
