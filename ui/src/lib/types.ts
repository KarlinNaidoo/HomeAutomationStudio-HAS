export type CapabilityKind =
  | 'on_off'
  | 'brightness'
  | 'color_rgb'
  | 'color_temp'
  | 'effect'
  | 'measurement'
  | 'binary_state'

export interface Capability {
  id: string
  kind: CapabilityKind
  component: string
  writable: boolean
  unit?: string
  min?: number
  max?: number
  deviceClass?: string
  options?: string[]
}

export interface DeviceDescriptor {
  id: string
  name: string
  adapterId: string
  manufacturer?: string
  model?: string
  firmware?: string
  capabilities: Capability[]
  metadata: Record<string, string>
}

export type StateValue = boolean | number | string | null

export interface DeviceSnapshot {
  descriptor: DeviceDescriptor
  online: boolean
  lastSeen: string
  state: Record<string, StateValue>
  /** Online, but the hub hasn't heard from it for a while (see lastSeen). */
  stale?: boolean
}

export type HomeEvent =
  | { type: 'snapshot'; devices: DeviceSnapshot[] }
  | { type: 'device_added'; device: DeviceDescriptor; timestamp: string }
  | { type: 'device_removed'; deviceId: string; timestamp: string }
  | { type: 'state_changed'; deviceId: string; changes: Record<string, StateValue>; timestamp: string }
  /** Also sent when only `stale` flips (online unchanged). */
  | { type: 'availability_changed'; deviceId: string; online: boolean; stale?: boolean; timestamp: string }
  | { type: 'command_issued'; command: { deviceId: string; capabilityId: string; value?: StateValue }; result: { success: boolean; error?: string }; source: string; timestamp: string }
  | { type: 'automation_triggered'; automationId: string; triggerDeviceId: string; timestamp: string }
  | { type: 'home_config_changed'; timestamp: string }
  | { type: 'automations_changed'; timestamp: string }

export interface StateMatch {
  deviceId: string
  capabilityId: string
  equalTo?: StateValue
  above?: number
  below?: number
}

/** What starts a rule: a device state, or (with `time` set) a time of day; then deviceId/capabilityId are empty. */
export interface Trigger extends StateMatch {
  /** "HH:mm", 24 h, in the hub's time zone. */
  time?: string
  /** 0 = Sunday ... 6 = Saturday; empty or missing = every day. */
  days?: number[]
  sun?: 'sunrise' | 'sunset'
  offsetMinutes?: number
}

export interface AutomationRule {
  id: string
  name: string
  enabled: boolean
  trigger: Trigger
  conditions: StateMatch[]
  actions: { deviceId: string; capabilityId: string; value: StateValue; delayMs?: number }[]
  cooldownMs: number
  /** Read-only, from the hub. */
  lastRunAt?: string | null
  /** Read-only: devices the rule refers to that the hub no longer knows. */
  missingDevices?: string[]
  /** A sunrise/sunset rule that can't run because the home has no location (reported by the hub). */
  needsLocation?: boolean
}

export interface Room {
  id: string
  name: string
  icon: string
  order: number
}

export interface DeviceMeta {
  name?: string
  roomId?: string
  icon?: string
  adopted: boolean
  favourite: boolean
  componentNames: Record<string, string>
}

export interface HomeSettings {
  homeName: string
  tariffPerKwh: number
  currency: string
  timeZone: string
  /** For sunrise/sunset automations; null or missing = not set. */
  latitude?: number | null
  longitude?: number | null
}

export interface HomeConfig {
  rooms: Room[]
  devices: Record<string, DeviceMeta>
  settings: HomeSettings
}

export interface HistoryPoint {
  time: string
  value: number | string | null
  min?: number
  max?: number
}

export interface MqttTrafficEntry {
  seq: number
  time: string
  direction: 'in' | 'out'
  topic: string
  payload: string
  retained: boolean
}

export interface EnergySummary {
  historyAvailable: boolean
  today: string
  powerNowW: number
  todayKwh: number
  todayCost: number
  tariffPerKwh: number
  currency: string
  meters: { deviceId: string; name: string; powerW?: number | null; days: { date: string; kwh: number }[] }[]
}
