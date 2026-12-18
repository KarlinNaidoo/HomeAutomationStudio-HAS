import { useEffect, useState } from 'react'
import { api } from '../lib/api'
import { deviceKind, primaryToggle } from '../lib/devices'
import { formatKwh, formatMoney, formatPower, greeting } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { effectiveValue } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { DeviceSnapshot, EnergySummary, StateValue } from '../lib/types'
import { DeviceTile } from '../components/DeviceTile'
import { DiscoveryTray } from '../components/DiscoveryTray'
import { PageHeader, StatTile } from '../components/Shell'

interface Props {
  home: HomeState
  onOpen: (id: string) => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

export function HomePage({ home, onOpen, onCommand }: Props) {
  const all = Object.values(home.devices).sort((a, b) => a.descriptor.name.localeCompare(b.descriptor.name))
  const adopted = (d: DeviceSnapshot) => home.config.devices[d.descriptor.id]?.adopted
  const fresh = all.filter((d) => !adopted(d))
  const inHome = all.filter(adopted)
  const online = all.filter((d) => d.online).length
  const lightsOn = all.filter((d) => {
    const k = deviceKind(d)
    const t = primaryToggle(d)
    return (k === 'light' || k === 'strip') && t && effectiveValue(home, d.descriptor.id, t.id) === true
  }).length
  const power = all.reduce((sum, d) => {
    const v = d.state['energy_power:measurement']
    return sum + (typeof v === 'number' ? v : 0)
  }, 0)
  const temps = all.flatMap((d) => d.descriptor.capabilities.filter((c) => c.deviceClass === 'temperature').map((c) => d.state[c.id])).filter((v): v is number => typeof v === 'number')
  const avgTemp = temps.length ? temps.reduce((a, b) => a + b, 0) / temps.length : undefined

  const [energy, setEnergy] = useState<EnergySummary>()
  useEffect(() => {
    const load = () => api.energy(1).then(setEnergy).catch(() => {})
    load()
    const t = setInterval(load, 30_000)
    return () => clearInterval(t)
  }, [])

  const favourites = inHome.filter((d) => home.config.devices[d.descriptor.id]?.favourite)
  const rooms = home.config.rooms
  const unassigned = inHome.filter((d) => !rooms.some((r) => r.id === home.config.devices[d.descriptor.id]?.roomId))

  return (
    <>
      <PageHeader
        title={greeting()}
        subtitle={new Date().toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long' })}
      />
      <div className="stats">
        <StatTile icon="grid" label="Devices online" value={`${online}/${all.length}`} sub={online === all.length ? 'All good' : `${all.length - online} offline`} />
        <StatTile icon="bulb" label="Lights on" value={lightsOn} />
        <StatTile icon="bolt" label="Using now" value={formatPower(power)} sub={energy ? `${formatKwh(energy.todayKwh)} today` : undefined} />
        <StatTile
          icon={avgTemp !== undefined ? 'thermometer' : 'bolt'}
          label={avgTemp !== undefined ? 'Indoor temperature' : 'Cost today'}
          value={avgTemp !== undefined ? `${avgTemp.toFixed(1)}°C` : energy ? formatMoney(energy.todayCost, energy.currency) : '–'}
          sub={avgTemp !== undefined && energy ? `${formatMoney(energy.todayCost, energy.currency)} spent today` : undefined}
        />
      </div>

      <DiscoveryTray home={home} devices={fresh} onOpen={onOpen} />

      {all.length === 0 && (
        <div className="empty glass">
          <Icon name="wifi" size={36} />
          <h2>Waiting for devices</h2>
          <p className="muted">Power on an ESPHome or Tasmota device pointed at this hub’s MQTT broker, or start the Sandbox. New devices appear here within a second.</p>
        </div>
      )}

      {favourites.length > 0 && (
        <RoomSection title="Favourites" icon="star" devices={favourites} home={home} onOpen={onOpen} onCommand={onCommand} />
      )}
      {rooms.map((r) => {
        const devices = inHome.filter((d) => home.config.devices[d.descriptor.id]?.roomId === r.id)
        return devices.length ? <RoomSection key={r.id} title={r.name} icon={r.icon} devices={devices} home={home} onOpen={onOpen} onCommand={onCommand} /> : null
      })}
      {unassigned.length > 0 && <RoomSection title="Other devices" icon="grid" devices={unassigned} home={home} onOpen={onOpen} onCommand={onCommand} />}
    </>
  )
}

function RoomSection({ title, icon, devices, home, onOpen, onCommand }: { title: string; icon: string } & Pick<Props, 'home' | 'onOpen' | 'onCommand'> & { devices: DeviceSnapshot[] }) {
  const on = devices.filter((d) => {
    const t = primaryToggle(d)
    return t && effectiveValue(home, d.descriptor.id, t.id) === true
  }).length
  return (
    <section className="room" aria-label={title}>
      <h2 className="room-title">
        <Icon name={icon} size={18} />
        {title}
        <span className="muted">{on ? `${on} on` : `${devices.length} device${devices.length === 1 ? '' : 's'}`}</span>
      </h2>
      <div className="tiles">
        {devices.map((d) => (
          <DeviceTile key={d.descriptor.id} home={home} device={d} onOpen={onOpen} onCommand={onCommand} />
        ))}
      </div>
    </section>
  )
}
