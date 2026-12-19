/** The hub's default rooms (GET {hub}/api/home on a fresh hub). */
export const HUB_DEFAULT_ROOMS: { id: string; name: string }[] = [
  { id: 'living-room', name: 'Living room' },
  { id: 'kitchen', name: 'Kitchen' },
  { id: 'bedroom', name: 'Bedroom' },
  { id: 'outside', name: 'Outside' },
  { id: 'garage', name: 'Garage' },
  { id: 'hallway', name: 'Hallway' },
]

/** Sandbox room ids whose hub counterpart has a different id. */
const ALIAS: Record<string, string> = { lounge: 'living-room', 'main-bedroom': 'bedroom', garden: 'outside', yard: 'outside' }

const norm = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, '')

/** The hub room a sandbox room corresponds to: same id, a known alias, or the same name. */
export function hubRoomFor(room: { id: string; name: string }, hubRooms = HUB_DEFAULT_ROOMS) {
  return hubRooms.find((h) => h.id === room.id)
    ?? hubRooms.find((h) => h.id === ALIAS[room.id])
    ?? hubRooms.find((h) => norm(h.name) === norm(room.name))
    ?? null
}

/** Label for a room picker: the hub's name when the room maps to one, with the sandbox name when it differs. */
export function roomOptionLabel(room: { id: string; name: string }, hubRooms = HUB_DEFAULT_ROOMS) {
  const hub = hubRoomFor(room, hubRooms)
  if (!hub || norm(hub.name) === norm(room.name)) return room.name
  return `${hub.name} (sandbox: ${room.name})`
}

/** Rooms in reading order of the floor plan (top row first, then left to right), for the stacked mobile list. */
export function stackedRooms<T extends { config: { x: number; y: number } }>(rooms: T[]): T[] {
  return [...rooms].sort((a, b) => a.config.y - b.config.y || a.config.x - b.config.x)
}
