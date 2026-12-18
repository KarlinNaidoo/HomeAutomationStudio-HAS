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
  | { type: 'command_issued'; command: { deviceId: string; capabilityId: string }; result: { success: boolean; error?: string }; source: string; timestamp: string }
  | { type: 'automation_triggered'; automationId: string; triggerDeviceId: string; timestamp: string }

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
