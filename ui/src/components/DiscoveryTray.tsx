import { useState } from 'react'
import { api } from '../lib/api'
import { deviceIcon, protocolLabel } from '../lib/devices'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { newRoomPlacement, suggestRoom } from '../lib/rooms'
import type { DeviceSnapshot } from '../lib/types'

/** Newly discovered devices waiting to be added to the home, with a room already guessed where we can. */
export function DiscoveryTray({ home, devices, onOpen }: { home: HomeState; devices: DeviceSnapshot[]; onOpen: (id: string) => void }) {
  const [chosen, setChosen] = useState<Record<string, string>>({})
  const [error, setError] = useState<string>()
  if (devices.length === 0) return null

  const roomFor = (id: string) => chosen[id] ?? suggestRoom(home, id)?.roomId ?? ''
  const created = new Set<string>()
  const add = async (id: string) => {
    const roomId = roomFor(id)
    const s = suggestRoom(home, id)
    // The guessed room may not exist yet ("Garage"): create it first.
    if (roomId && s && s.roomId === roomId && !s.exists && !created.has(roomId)) {
      created.add(roomId)
      await api.saveRoom({ id: s.roomId, name: s.name, icon: s.icon, order: newRoomPlacement(home.config.rooms, s.name).order + created.size - 1 })
    }
    await api.updateDevice(id, { adopted: true, roomId })
  }
  const addAll = async () => {
    for (const d of devices) await add(d.descriptor.id)
  }
  const run = (p: Promise<unknown>) => p.then(() => setError(undefined)).catch((e: Error) => setError(`Couldn’t add the device: ${e.message}`))

  return (
    <section className="discovery glass" aria-label="New devices">
      <div className="section-head">
        <h2>
          <span className="pulse" aria-hidden="true" />
          {devices.length === 1 ? '1 new device found' : `${devices.length} new devices found`}
        </h2>
        {devices.length > 1 && (
          <button type="button" className="btn" aria-label={`Add all ${devices.length} new devices`} onClick={() => run(addAll())}>
            Add all
          </button>
        )}
      </div>
      {error && (
        <p className="banner warn" role="alert">
          {error}
        </p>
      )}
      <ul className="discovery-list">
        {devices.map((d) => {
          const id = d.descriptor.id
          const s = suggestRoom(home, id)
          const name = displayName(home, id)
          return (
            <li key={id} className="discovery-item glass-inset">
              <span className="tile-icon">
                <Icon name={deviceIcon(d)} />
              </span>
              <button type="button" className="discovery-name" aria-label={`Open ${name}`} onClick={() => onOpen(id)}>
                <strong>{name}</strong>
                <span className="muted">
                  {protocolLabel(d.descriptor)}
                  {d.descriptor.model ? ` · ${d.descriptor.model}` : ''}
                </span>
              </button>
              <select aria-label={`Room for ${name}`} value={roomFor(id)} onChange={(e) => setChosen((r) => ({ ...r, [id]: e.target.value }))}>
                <option value="">Choose room…</option>
                {home.config.rooms.map((r) => (
                  <option key={r.id} value={r.id}>
                    {r.name}
                  </option>
                ))}
                {s && !s.exists && <option value={s.roomId}>{s.name} (new)</option>}
              </select>
              <button type="button" className="btn primary" aria-label={`Add ${name}`} onClick={() => run(add(id))}>
                Add
              </button>
            </li>
          )
        })}
      </ul>
    </section>
  )
}
