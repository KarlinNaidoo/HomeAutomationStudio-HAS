export type Stage =
  | 'Off' | 'Booting' | 'Provisioning' | 'WifiScanning' | 'WifiConnecting' | 'WifiFailed'
  | 'Dhcp' | 'Mdns' | 'MqttConnecting' | 'MqttFailed' | 'Online'

export interface PartConfig {
  id: string
  part: string
  name: string
  pins: Record<string, string>
  options: Record<string, number>
  drives?: string | null
}

export interface DeviceConfig {
  id: string
  name: string
  roomId: string
  mac: string
  board: string
  firmware: string
  parts: PartConfig[]
  supplyMa: number
  powered: boolean
  provisioned: boolean
  wifiSsid?: string | null
  wifiPassword?: string | null
}

export interface DesignIssue { level: 'error' | 'warning' | 'info'; message: string; partId?: string | null }
export interface PowerBudget { idleMa: number; peakMa: number; supplyMa: number; summary: string }

export interface HubView {
  discovered: boolean
  online: boolean
  capabilities: number
  storedPoints: number
  storedCapability?: string | null
  lastSeen?: string | null
  state?: Record<string, unknown> | null
}

export interface DeviceView {
  id: string
  config: DeviceConfig
  boardName: string
  nodeName: string
  hostname: string
  hubId: string
  stage: Stage
  stageDetail?: string | null
  reached: Stage[]
  ip?: string | null
  rssi: number
  bootedAt?: string | null
  onlineSince?: string | null
  boots: number
  brownouts: number
  currentMa: number
  mqttConnected: boolean
  readings: Record<string, unknown>
  contacts: Record<string, boolean>
  hub?: HubView | null
  power: PowerBudget
  issues: DesignIssue[]
}

export interface RoomConfig {
  id: string
  name: string
  signal: number
  insulation: number
  windowLux: number
  outdoor: boolean
  x: number
  y: number
  w: number
  h: number
}

export interface RoomView {
  config: RoomConfig
  temperature: number
  humidity: number
  lux: number
  soil: number
  occupants: string[]
  motion: boolean
  tempHistory: number[]
  humidityHistory: number[]
}

export interface NetworkConfig {
  ssid: string
  password: string
  routerOn: boolean
  brokerReachable: boolean
  flaky: boolean
  interferenceDb: number
  subnet: string
}

export interface GeyserView { waterTemp: number; setpoint: number; heating: boolean; relayOn: boolean; thermostatClosed: boolean }

export interface WorldView {
  simTime: string
  speed: number
  paused: boolean
  people: number
  outdoor: number
  daylight: number
  pressure: number
  mains: number
  network: NetworkConfig
  broker: string
  hub: { hubReachable: boolean; analyticsReachable: boolean; hubDevices: number; error?: string | null; checkedAt?: string | null }
  hubUrl: string
  rooms: RoomView[]
  away: string[]
  events: string[]
  geysers: Record<string, GeyserView>
  devices: DeviceView[]
  mdns: { deviceId: string; host: string; ip: string; services: string[]; since: string }[]
  leases: { mac: string; ip: string; device?: string | null }[]
}

export interface MqttPacket { outbound: boolean; topic: string; payload: string; retain: boolean; at: string }

export interface FeedEntry { seq: number; kind: 'serial' | 'mqtt'; deviceId: string; line?: string | null; packet?: MqttPacket | null }

export interface PinInfo { name: string; flags: string; note?: string | null }

export interface BoardSpec {
  id: string
  name: string
  chip: string
  family: string
  summary: string
  platformBoard: string
  firmwares: string[]
  pins: PinInfo[]
  idleMa: number
  hasBle: boolean
  isProduct: boolean
  radio?: string | null
  defaultSda: string
  defaultScl: string
}

export interface EntitySpec { key: string; label: string; kind: string; unit?: string | null; accuracy: number; resolution: number }

export interface PartSpec {
  id: string
  name: string
  category: string
  summary: string
  interface: string
  pinRoles: string[]
  outputRoles: string[]
  supply: string
  activeMa: number
  i2cAddress?: number | null
  minIntervalSeconds: number
  warmupSeconds: number
  readFailureRate: number
  entities: EntitySpec[]
  defaultOptions: Record<string, number>
  notes: string[]
}

export interface Catalog { boards: BoardSpec[]; parts: PartSpec[] }

export interface DesignCheck {
  issues: DesignIssue[]
  power: PowerBudget
  entities: { objectId: string; name: string; kind: string; unit?: string | null }[]
  config: string
}
