import type { Catalog, CircuitLive, CircuitPlan, DesignCheck, DeviceConfig, NetworkConfig, PartConfig, RoomConfig } from './types'

async function call<T = void>(method: string, url: string, body?: unknown): Promise<T> {
  const res = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!res.ok) {
    let msg = `${res.status} ${res.statusText}`
    try { msg = (await res.json()).error ?? msg } catch { /* not json */ }
    throw new Error(msg)
  }
  const text = await res.text()
  return (text ? JSON.parse(text) : undefined) as T
}

export interface DeviceDraft {
  name?: string
  roomId?: string
  board?: string
  firmware?: string
  parts?: PartConfig[]
  supplyMa?: number
  supplyVolts?: number
  supplyKind?: string
  provisioned?: boolean
  wifiSsid?: string
  wifiPassword?: string
}

/** Network settings to save: leave password out to keep the current one. */
export type NetworkUpdate = Omit<NetworkConfig, 'password' | 'hasPassword'> & { password?: string }

export const api = {
  catalog: () => call<Catalog>('GET', '/api/catalog'),
  check: (d: Partial<DeviceConfig>) => call<DesignCheck>('POST', '/api/design/check', d),
  circuit: (id: string) => call<{ plan: CircuitPlan; live?: CircuitLive | null }>('GET', `/api/devices/${id}/circuit`),
  serial: (id: string) => call<string[]>('GET', `/api/devices/${id}/serial`),
  addDevice: (d: DeviceDraft) => call<DeviceConfig>('POST', '/api/devices', d),
  updateDevice: (id: string, d: DeviceDraft) => call('PATCH', `/api/devices/${id}`, d),
  removeDevice: (id: string) => call('DELETE', `/api/devices/${id}`),
  act: (id: string, action: string, args?: Record<string, string>) => call('POST', `/api/devices/${id}/actions/${action}`, args),
  network: (n: NetworkUpdate) => call('PUT', '/api/network', n),
  sim: (s: { speed?: number; paused?: boolean; people?: number; hour?: number }) => call('PUT', '/api/sim', s),
  addRoom: (r: Partial<RoomConfig>) => call<RoomConfig>('POST', '/api/rooms', r),
  updateRoom: (id: string, r: Partial<RoomConfig>) => call('PATCH', `/api/rooms/${id}`, r),
  removeRoom: (id: string) => call('DELETE', `/api/rooms/${id}`),
  walk: (id: string) => call('POST', `/api/rooms/${id}/walk`),
  reset: () => call('POST', '/api/reset'),
}
