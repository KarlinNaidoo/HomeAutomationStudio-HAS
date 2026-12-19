import { useEffect, useState } from 'react'
import { api } from '../lib/api'
import { formatPower, greeting } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { climateOf, isOutdoor, placeInSuggestedRooms, powerOf, suggestRoom } from '../lib/rooms'
import type { LinkStatus } from '../lib/useHome'
import type { DeviceSnapshot, EnergySummary, StateValue } from '../lib/types'
import { DiscoveryTray } from '../components/DiscoveryTray'
import { DeviceChip, RoomCard } from '../components/RoomCard'
import { HouseOverview, RoomPanel } from '../components/HomeSidePanel'

interface Props {
  home: HomeState
  status: LinkStatus
  onOpen: (id: string) => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

const UNPLACED = '__unplaced'

export function HomePage({ home, status, onOpen, onCommand }: Props) {
  const [selected, setSelected] = useState<string | null>(null)
  const [placing, setPlacing] = useState(false)
  const [energy, setEnergy] = useState<EnergySummary>()
  useEffect(() => {
    const load = () => api.energy(1).then(setEnergy).catch(() => setEnergy(undefined))
    load()
    const t = setInterval(load, 30_000)
    return () => clearInterval(t)
  }, [])

  const rooms = home.config.rooms
  const roomOf = (d: DeviceSnapshot) => {
    const r = home.config.devices[d.descriptor.id]?.roomId
    return r && rooms.some((x) => x.id === r) ? r : undefined
  }
  const byName = (a: DeviceSnapshot, b: DeviceSnapshot) => displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id))
  // Devices that are offline and not in any room are leftovers (old simulators, retired boards): keep them on the Devices page only.
  const visible = Object.values(home.devices)
    .filter((d) => d.online || roomOf(d))
    .sort(byName)
  const adopted = (d: DeviceSnapshot) => home.config.devices[d.descriptor.id]?.adopted
  const fresh = visible.filter((d) => !adopted(d))
  const inHome = visible.filter(adopted)
  const unplaced = inHome.filter((d) => !roomOf(d))
  const placeable = unplaced.filter((d) => suggestRoom(home, d.descriptor.id))

  // Count every device the hub knows (same as the Network page), not just the ones shown here.
  const all = Object.values(home.devices)
  const online = all.filter((d) => d.online).length
  const powerW = powerOf(visible)
  const meterIds = visible.filter((d) => d.descriptor.capabilities.some((c) => c.id === 'energy_power:measurement')).map((d) => d.descriptor.id)
  const indoorDevices = inHome.filter((d) => !isOutdoor(rooms.find((r) => r.id === roomOf(d))))
  const indoor = climateOf(indoorDevices)
  const favourites = inHome.filter((d) => home.config.devices[d.descriptor.id]?.favourite)

  const roomDevices = (id: string) => (id === UNPLACED ? unplaced : inHome.filter((d) => roomOf(d) === id))
  const selRoom = selected === UNPLACED ? { id: UNPLACED, name: 'Not in a room', icon: 'grid' } : rooms.find((r) => r.id === selected)
  const toggleRoom = (id: string) => setSelected((s) => (s === id ? null : id))

  const placeAll = async () => {
    setPlacing(true)
    try {
      await placeInSuggestedRooms(home, placeable.map((d) => d.descriptor.id))
    } finally {
      setPlacing(false)
    }
  }

  return (
    <div className={`home-layout${selRoom ? ' room-open' : ''}`}>
      <div className="home-main">
        <header className="home-head">
          <div>
            <h1>{greeting()}</h1>
            <p className="muted">{new Date().toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long' })}</p>
          </div>
          <div className="pills" aria-label="House status">
            <span className={`pill ${status === 'live' ? 'ok' : 'warn'}`}>{status === 'live' ? 'Live' : status === 'connecting' ? 'Connecting' : 'Reconnecting'}</span>
            <span className={`pill ${online === all.length ? 'ok' : 'warn'}`} title="Devices online (see the Network page)">
              {online} of {all.length} online
            </span>
            {energy?.historyAvailable && <span className="pill ok">History recording</span>}
            <span className="pill">
              <Icon name="bolt" size={12} /> {formatPower(powerW)}
            </span>
          </div>
        </header>

        <DiscoveryTray home={home} devices={fresh} onOpen={onOpen} />

        {visible.length === 0 && (
          <div className="empty glass">
            <Icon name="wifi" size={36} />
            <h2>Waiting for devices</h2>
            <p className="muted">Power on an ESPHome or Tasmota device pointed at this hub’s MQTT broker, or start the Sandbox. New devices appear here within a second.</p>
          </div>
        )}

        {favourites.length > 0 && (
          <div className="fav-row" aria-label="Favourites">
            <Icon name="star" size={14} />
            {favourites.map((d) => (
              <DeviceChip key={d.descriptor.id} home={home} device={d} onOpen={onOpen} onCommand={onCommand} />
            ))}
          </div>
        )}

        {inHome.length > 0 && (
          <div className="house-grid">
            {rooms.map((r) => (
              <RoomCard
                key={r.id}
                home={home}
                name={r.name}
                icon={r.icon}
                outdoor={isOutdoor(r)}
                devices={roomDevices(r.id)}
                selected={selected === r.id}
                onSelect={() => toggleRoom(r.id)}
                onOpen={onOpen}
                onCommand={onCommand}
              />
            ))}
            {unplaced.length > 0 && (
              <RoomCard
                home={home}
                name="Not in a room"
                icon="grid"
                devices={unplaced}
                selected={selected === UNPLACED}
                onSelect={() => toggleRoom(UNPLACED)}
                onOpen={onOpen}
                onCommand={onCommand}
                footerAction={
                  placeable.length > 0 && (
                    <button type="button" className="btn small primary place-all" onClick={placeAll} disabled={placing}>
                      <Icon name="sparkle" size={14} />
                      {placing ? 'Placing…' : `Place ${placeable.length} in suggested rooms`}
                    </button>
                  )
                }
              />
            )}
          </div>
        )}
      </div>

      {selRoom && <div className="side-backdrop" onClick={() => setSelected(null)} aria-hidden="true" />}
      <aside className="home-side glass" aria-label="Details">
        {selRoom ? (
          <RoomPanel
            key={selRoom.id}
            home={home}
            name={selRoom.name}
            icon={selRoom.icon}
            devices={roomDevices(selRoom.id)}
            climate={climateOf(roomDevices(selRoom.id))}
            onClose={() => setSelected(null)}
            onOpen={onOpen}
            onCommand={onCommand}
          />
        ) : (
          <HouseOverview home={home} indoor={indoor} powerW={powerW} meterIds={meterIds} energy={energy} onOpen={onOpen} />
        )}
      </aside>
    </div>
  )
}
