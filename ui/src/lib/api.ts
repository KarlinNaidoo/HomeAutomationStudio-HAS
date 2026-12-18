import type { AutomationRule, StateValue } from './types'

export class ApiError extends Error {}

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
    throw new ApiError(message)
  }
  return res.status === 204 ? (undefined as T) : ((await res.json()) as T)
}

export const api = {
  sendCommand: (deviceId: string, capability: string, value: StateValue) =>
    call<{ success: boolean }>(`/api/devices/${encodeURIComponent(deviceId)}/commands`, {
      method: 'POST',
      body: JSON.stringify({ capability, value }),
    }),
  automations: () => call<AutomationRule[]>('/api/automations'),
  saveAutomation: (rule: AutomationRule) =>
    call<AutomationRule>(`/api/automations/${encodeURIComponent(rule.id)}`, { method: 'PUT', body: JSON.stringify(rule) }),
  deleteAutomation: (id: string) => call<void>(`/api/automations/${encodeURIComponent(id)}`, { method: 'DELETE' }),
}
