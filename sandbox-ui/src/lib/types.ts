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
  supplyVolts: number
  supplyKind: string
  powered: boolean
  provisioned: boolean
  wifiSsid?: string | null
  /** Redacted by the server: may be missing, "" or a mask. Never read it back; use hasWifiPassword. */
  wifiPassword?: string | null
  hasWifiPassword?: boolean | null
  /** Optional server hint: whether the stored credentials match the router. */
  wifiMatchesRouter?: boolean | null
}

export type IssueCategory = 'power' | 'safety' | 'wiring' | 'info'
export interface DesignIssue {
  level: 'error' | 'warning' | 'info'
  message: string
  partId?: string | null
  /** Stable id such as "supply.too-small" or "mains.meter-danger" (newer sandboxes). */
  code?: string | null
  /** What the issue is about (newer sandboxes); older payloads leave it out. */
  category?: IssueCategory | null
}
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
  circuit?: CircuitLive | null
  issues: DesignIssue[]
  /** Newer sandboxes: true while the device is not online; readings then hold the last values it sent. */
  readingsStale?: boolean | null
  /** Real time of the last reading update. */
  readingsAt?: string | null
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
  /** Redacted by the server: may be missing, "" or a mask. Never read it back; use hasPassword. */
  password?: string | null
  hasPassword?: boolean | null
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

export interface FeedEntry {
  seq: number
  kind: 'serial' | 'mqtt'
  deviceId: string
  line?: string | null
  packet?: MqttPacket | null
  /** Real UTC time (newer sandboxes). */
  at?: string | null
  /** House-clock time with offset, same clock as WorldView.simTime (newer sandboxes). */
  simAt?: string | null
}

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

export interface SupplyOption { id: string; kind: string; volts: number; ma: number; label: string }

export interface Catalog { boards: BoardSpec[]; parts: PartSpec[]; supplies: SupplyOption[] }

export interface Rail {
  id: string
  label: string
  volts: number
  source: string
  sourceRef: string
  capacityA: number
  peakA: number
  idleA: number
  loads: string[]
  fedFrom?: string | null
}

export interface BomItem { ref: string; category: string; name: string; spec: string; qty: number; why: string; added: boolean }

export interface StripPlan {
  partId: string
  name: string
  chip: string
  volts: number
  leds: number
  lengthM: number
  peakA: number
  dropUnfedV: number
  feeds: number
  recommendedFeeds: number
  endVolts: number
  minVolts: number
  feedAtM: number[]
  feedWire: string
  feedWireDropV: number
  fuse: string
  psus: number
  brightnessCapPct?: number | null
  data: string
  dataFix: string
  /** False when the strip can't physically work as wired (endVolts is then clamped at 0). Newer sandboxes. */
  workable?: boolean | null
  /** Strip copper resistance per metre (both rails), default 0.14. */
  ohmPerM?: number
}

export interface SchematicPin { name: string; net: string; kind: 'power' | 'gnd' | 'signal' | 'out' }
export interface SchematicBlock { ref: string; title: string; subtitle: string; kind: string; column: number; pins: SchematicPin[]; part?: string | null; /** The part's id on the device (newer sandboxes). */ partId?: string | null }
export interface SchematicLink {
  fromRef: string
  fromPin: string
  toRef: string
  toPin: string
  net: string
  kind: string
  inline: { kind: string; label: string }[]
  note?: string | null
}
export interface Schematic { rails: { id: string; label: string; volts: number; color: string }[]; blocks: SchematicBlock[]; links: SchematicLink[] }

export interface CircuitPlan {
  supply: string
  rails: Rail[]
  bom: BomItem[]
  strips: StripPlan[]
  issues: DesignIssue[]
  schematic: Schematic
  runtime?: string | null
}

export interface CircuitLive { railLoadA: Record<string, number>; stripEndVolts: Record<string, number>; overload?: string | null }

export interface DesignCheck {
  issues: DesignIssue[]
  power: PowerBudget
  circuit: CircuitPlan
  entities: { objectId: string; name: string; kind: string; unit?: string | null; key?: string | null; deviceClass?: string | null }[]
  config: string
}

/** Whether a password is set, tolerating every way the server may redact it. */
export function passwordIsSet(value: string | null | undefined, flag: boolean | null | undefined) {
  if (flag != null) return flag
  return !!value
}

/** A password value the server sent in clear (not missing, empty or masked), or null. */
export function readablePassword(value: string | null | undefined) {
  if (!value || /^[*•x]+$/i.test(value) || /redacted|hidden/i.test(value)) return null
  return value
}
