import { useState } from 'react'
import { api } from '../lib/api'
import { deviceIcon, protocolLabel } from '../lib/devices'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { DeviceSnapshot } from '../lib/types'

/** Newly discovered devices waiting to be added to the home. */
export function DiscoveryTray({ home, devices, onOpen }: { home: HomeState; devices: DeviceSnapshot[]; onOpen: (id: string) => void }) {
  const [rooms, setRooms] = useState<Record<string, string>>({})
  if (devices.length === 0) return null
  const add = (id: string) => api.updateDevice(id, { adopted: true, roomId: rooms[id] ?? '' })
  return (
    <section className="discovery glass" aria-label="New devices">
      <div className="section-head">
        <h2>
          <span className="pulse" aria-hidden="true" />
          {devices.length === 1 ? '1 new device found' : `${devices.length} new devices found`}
        </h2>
        {devices.length > 1 && (
          <button type="button" className="btn" onClick={() => Promise.all(devices.map((d) => add(d.descriptor.id)))}>
            Add all
          </button>
        )}
      </div>
      <ul className="discovery-list">
        {devices.map((d) => {
          const id = d.descriptor.id
          return (
            <li key={id} className="discovery-item glass-inset">
              <span className="tile-icon">
                <Icon name={deviceIcon(d)} />
              </span>
              <button type="button" className="discovery-name" onClick={() => onOpen(id)}>
                <strong>{displayName(home, id)}</strong>
                <span className="muted">
                  {protocolLabel(d.descriptor.adapterId)}
                  {d.descriptor.model ? ` · ${d.descriptor.model}` : ''}
                </span>
              </button>
              <select aria-label={`Room for ${displayName(home, id)}`} value={rooms[id] ?? ''} onChange={(e) => setRooms((r) => ({ ...r, [id]: e.target.value }))}>
                <option value="">Choose room…</option>
                {home.config.rooms.map((r) => (
                  <option key={r.id} value={r.id}>
                    {r.name}
                  </option>
                ))}
              </select>
              <button type="button" className="btn primary" onClick={() => add(id)}>
                Add
              </button>
            </li>
          )
        })}
      </ul>
    </section>
  )
}
