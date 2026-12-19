import { useMemo, useState } from 'react'
import { deviceIcon, deviceSummary, disambiguation, protocolLabel, staleHint } from '../lib/devices'
import { plural, timeAgo } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { PageHeader } from '../components/Shell'
import { Segmented } from '../components/Controls'

type Filter = 'all' | 'online' | 'offline' | 'new'

export function DevicesPage({ home, onOpen }: { home: HomeState; onOpen: (id: string) => void }) {
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState<Filter>('all')
  const rooms = Object.fromEntries(home.config.rooms.map((r) => [r.id, r.name]))
  const list = useMemo(() => {
    const q = query.trim().toLowerCase()
    return Object.values(home.devices)
      .filter((d) => {
        const meta = home.config.devices[d.descriptor.id]
        if (filter === 'online' && !d.online) return false
        if (filter === 'offline' && d.online) return false
        if (filter === 'new' && meta?.adopted) return false
        if (!q) return true
        return [displayName(home, d.descriptor.id), d.descriptor.model, d.descriptor.id, rooms[meta?.roomId ?? '']]
          .filter(Boolean)
          .some((s) => s!.toLowerCase().includes(q))
      })
      .sort((a, b) => displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id)))
  }, [home, query, filter, rooms])

  return (
    <>
      <PageHeader title="Devices" subtitle={`${plural(Object.keys(home.devices).length, 'device')} discovered`} />
      <div className="toolbar">
        <label className="search glass">
          <Icon name="search" size={18} />
          <input aria-label="Search devices" placeholder="Search by name, room or model" value={query} onChange={(e) => setQuery(e.target.value)} />
        </label>
        <Segmented
          label="Filter devices"
          value={filter}
          onChange={setFilter}
          options={[
            { value: 'all', label: 'All' },
            { value: 'online', label: 'Online' },
            { value: 'offline', label: 'Offline' },
            { value: 'new', label: 'New' },
          ]}
        />
      </div>
      <div className="device-table glass" role="table" aria-label="Devices">
        <div className="row head" role="row">
          <span role="columnheader">Device</span>
          <span role="columnheader">Room</span>
          <span role="columnheader">Status</span>
          <span role="columnheader">Connects via</span>
          <span role="columnheader">Last seen</span>
        </div>
        {list.map((d) => {
          const id = d.descriptor.id
          const meta = home.config.devices[id]
          const tag = disambiguation(home, id)
          const stale = staleHint(d)
          return (
            <button type="button" className="row" role="row" key={id} onClick={() => onOpen(id)}>
              <span role="cell" className="cell-name">
                <span className="tile-icon small">
                  <Icon name={deviceIcon(d, meta?.icon)} size={18} />
                </span>
                <span>
                  <strong>
                    {displayName(home, id)}
                    {tag && <span className={`name-tag${tag === 'offline' ? ' offline' : ''}`}>{tag}</span>}
                  </strong>
                  <small className="muted">{d.descriptor.model ?? id}</small>
                </span>
              </span>
              <span role="cell">{meta?.roomId ? rooms[meta.roomId] : meta?.adopted ? '–' : <em className="new-pill">New</em>}</span>
              <span role="cell">
                <i className={`dot ${!d.online ? 'down' : stale ? 'stale' : 'up'}`} /> {deviceSummary(home, d)}
                {stale && <small className="stale-hint">{stale}</small>}
              </span>
              <span role="cell">{protocolLabel(d.descriptor)}</span>
              <span role="cell" className="muted">
                {timeAgo(d.lastSeen)}
              </span>
            </button>
          )
        })}
        {list.length === 0 && <p className="muted pad">No devices match.</p>}
      </div>
    </>
  )
}
