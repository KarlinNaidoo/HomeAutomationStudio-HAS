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
}

export type HomeEvent =
  | { type: 'snapshot'; devices: DeviceSnapshot[] }
  | { type: 'device_added'; device: DeviceDescriptor; timestamp: string }
  | { type: 'device_removed'; deviceId: string; timestamp: string }
  | { type: 'state_changed'; deviceId: string; changes: Record<string, StateValue>; timestamp: string }
  | { type: 'availability_changed'; deviceId: string; online: boolean; timestamp: string }
  | { type: 'command_issued'; command: { deviceId: string; capabilityId: string; value?: StateValue }; result: { success: boolean; error?: string }; source: string; timestamp: string }
  | { type: 'automation_triggered'; automationId: string; triggerDeviceId: string; timestamp: string }
  | { type: 'home_config_changed'; timestamp: string }

export interface StateMatch {
  deviceId: string
  capabilityId: string
  equalTo?: StateValue
  above?: number
  below?: number
}

export interface AutomationRule {
  id: string
  name: string
  enabled: boolean
  trigger: StateMatch
  conditions: StateMatch[]
  actions: { deviceId: string; capabilityId: string; value: StateValue; delayMs?: number }[]
  cooldownMs: number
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
