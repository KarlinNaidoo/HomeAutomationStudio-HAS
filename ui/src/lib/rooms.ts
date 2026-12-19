import { api } from './api'
import { isAirTemperature, primaryToggle } from './devices'
import { slug, uniqueId } from './format'
import type { HomeState } from './homeState'
import { displayName, effectiveValue } from './homeState'
import type { DeviceSnapshot, Room } from './types'

/** Rooms we know how to recognise from a device's name or the area its firmware reports. */
export const ROOM_PRESETS: { id: string; name: string; icon: string; words: string[] }[] = [
  { id: 'kids-room', name: 'Kids room', icon: 'bed', words: ['kids', 'kids room', 'nursery', 'playroom'] },
  { id: 'living-room', name: 'Living room', icon: 'sofa', words: ['lounge', 'living', 'living room', 'family room', 'tv room'] },
  { id: 'bedroom', name: 'Bedroom', icon: 'bed', words: ['bedroom', 'bedside', 'main bedroom'] },
  { id: 'kitchen', name: 'Kitchen', icon: 'chef', words: ['kitchen', 'scullery', 'pantry'] },
  { id: 'garage', name: 'Garage', icon: 'garage', words: ['garage', 'workshop'] },
  { id: 'hallway', name: 'Hallway', icon: 'home', words: ['hallway', 'hall', 'entrance', 'front door', 'passage'] },
  { id: 'bathroom', name: 'Bathroom', icon: 'bath', words: ['bathroom', 'bath', 'shower', 'toilet'] },
  { id: 'office', name: 'Office', icon: 'desk', words: ['office', 'study'] },
  { id: 'outside', name: 'Outside', icon: 'tree', words: ['garden', 'outside', 'outdoor', 'lawn', 'patio', 'pool', 'yard', 'braai'] },
]

export interface RoomSuggestion {
  roomId: string
  name: string
  icon: string
  /** False when the room still has to be created. */
  exists: boolean
}

const norm = (s: string) => ` ${s.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim()} `
const hasWord = (text: string, word: string) => text.includes(norm(word))

/**
 * Best guess for where a device lives: the area its firmware reports (HA `suggested_area`)
 * first, then a room name inside the device's name ("Lounge bulb" -> Living room).
 */
export function suggestRoom(home: Pick<HomeState, 'devices' | 'config'>, deviceId: string): RoomSuggestion | undefined {
  const d = home.devices[deviceId]
  if (!d) return undefined
  const texts = [d.descriptor.metadata?.area, displayName(home, deviceId), d.descriptor.name].filter((s): s is string => !!s).map(norm)
  for (const text of texts) {
    const own = home.config.rooms.find((r) => hasWord(text, r.name))
    if (own) return { roomId: own.id, name: own.name, icon: own.icon, exists: true }
    const preset = ROOM_PRESETS.find((p) => p.words.some((w) => hasWord(text, w)))
    if (preset) {
      const existing = home.config.rooms.find((r) => r.id === preset.id)
      return existing
        ? { roomId: existing.id, name: existing.name, icon: existing.icon, exists: true }
        : { roomId: preset.id, name: preset.name, icon: preset.icon, exists: false }
    }
  }
  return undefined
}

/** Places devices in their suggested rooms, creating rooms that don't exist yet. Never touches placed devices. */
export async function placeInSuggestedRooms(home: Pick<HomeState, 'devices' | 'config'>, deviceIds: string[], adopt = false) {
  const created = new Set<string>()
  for (const id of deviceIds) {
    const s = suggestRoom(home, id)
    if (!s) continue
    if (!s.exists && !created.has(s.roomId)) {
      await api.saveRoom({ id: s.roomId, name: s.name, icon: s.icon, order: newRoomPlacement(home.config.rooms, s.name).order + created.size })
      created.add(s.roomId)
    }
    await api.updateDevice(id, adopt ? { adopted: true, roomId: s.roomId } : { roomId: s.roomId })
  }
}

export interface Climate {
  temperature?: number
  humidity?: number
  lux?: number
}

const avg = (xs: number[]) => (xs.length ? xs.reduce((a, b) => a + b, 0) / xs.length : undefined)

/** Average temperature, humidity and light of the given devices' sensors. */
export function climateOf(devices: DeviceSnapshot[]): Climate {
  const pick = (test: (c: DeviceSnapshot['descriptor']['capabilities'][number], d: DeviceSnapshot) => boolean) =>
    devices.flatMap((d) => (d.online ? d.descriptor.capabilities.filter((c) => test(c, d)).map((c) => d.state[c.id]) : [])).filter((v): v is number => typeof v === 'number')
  return {
    // Only air temperatures: a geyser or pipe probe would skew the room average.
    temperature: avg(pick((c, d) => isAirTemperature(d, c))),
    humidity: avg(pick((c) => c.kind === 'measurement' && c.deviceClass === 'humidity')),
    lux: avg(pick((c) => c.kind === 'measurement' && (c.deviceClass === 'illuminance' || c.unit === 'lx'))),
  }
}

/** A new room's id (its name as a slug, then -2, -3... if taken) and an order after every existing room. */
export const MAX_ROOM_NAME = 60

/** Why a room name can't be used, or undefined when it can. `exceptId` is the room being renamed. */
export function roomNameProblem(rooms: Pick<Room, 'id' | 'name'>[], name: string, exceptId?: string): string | undefined {
  const n = name.trim()
  if (!n) return 'A room needs a name.'
  if (n.length > MAX_ROOM_NAME) return `Room names can be at most ${MAX_ROOM_NAME} characters.`
  const key = n.toLowerCase().replace(/\s+/g, ' ')
  if (rooms.some((r) => r.id !== exceptId && r.name.trim().toLowerCase().replace(/\s+/g, ' ') === key)) return `There is already a room called “${n}”.`
  return undefined
}

export function newRoomPlacement(rooms: Pick<Room, 'id' | 'order'>[], name: string): { id: string; order: number } {
  return {
    id: uniqueId(slug(name), rooms.map((r) => r.id)),
    order: rooms.length ? Math.max(...rooms.map((r) => r.order ?? 0)) + 1 : 0,
  }
}

export function powerOf(devices: DeviceSnapshot[]): number {
  return devices.reduce((s, d) => {
    const v = d.state['energy_power:measurement']
    return s + (typeof v === 'number' ? v : 0)
  }, 0)
}

export function onCount(home: Pick<HomeState, 'devices' | 'pending'>, devices: DeviceSnapshot[]): number {
  return devices.filter((d) => {
    const t = primaryToggle(d)
    return d.online && t && effectiveValue(home, d.descriptor.id, t.id) === true
  }).length
}

export function isOutdoor(room?: Pick<Room, 'id' | 'name'>): boolean {
  if (!room) return false
  const t = norm(`${room.id} ${room.name}`)
  return ['outside', 'outdoor', 'garden', 'patio', 'yard'].some((w) => hasWord(t, w))
}
