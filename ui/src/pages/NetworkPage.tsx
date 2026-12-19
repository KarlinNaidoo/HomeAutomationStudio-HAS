import { useMemo, useState } from 'react'
import { formatUptime, protocolLabel, staleHint, uptimeSeconds, wifiSignal } from '../lib/devices'
import { formatTime, timeAgo } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { useMqttTraffic } from '../lib/useMqttTraffic'
import type { DeviceSnapshot, MqttTrafficEntry } from '../lib/types'
import { PageHeader } from '../components/Shell'
import { SignalBars } from '../components/SignalBars'

const isDiscovery = (topic: string) => topic.startsWith('homeassistant/') || topic.startsWith('tasmota/discovery/')

/** Finds the device a raw MQTT topic belongs to, by its base topic ("tele/<topic>/STATE", "<topic>/sensor/x/state") or id. */
export function deviceForTopic(devices: DeviceSnapshot[], topic: string): DeviceSnapshot | undefined {
  const segs = topic.split('/')
  const matches = devices.filter((d) => {
    const base = d.descriptor.metadata.topic
    if (base && segs.includes(base)) return true
    const key = d.descriptor.id.split(':')[1]
    return !!key && segs.some((s) => s.toLowerCase() === key.toLowerCase())
  })
  // Two devices can share a base topic (an old board and its replacement): prefer the one that has this entity.
  return matches.find((d) => d.descriptor.capabilities.some((c) => segs.includes(c.component))) ?? matches.find((d) => d.online) ?? matches[0]
}

export function NetworkPage({ home, onOpen }: { home: HomeState; onOpen: (id: string) => void }) {
  const devices = Object.values(home.devices).sort((a, b) => Number(b.online) - Number(a.online) || displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id)))
  const rooms = Object.fromEntries(home.config.rooms.map((r) => [r.id, r.name]))
  const online = devices.filter((d) => d.online).length
  const signals = devices.filter((d) => d.online).map(wifiSignal).filter((v): v is number => v !== undefined)
  const weakest = signals.length ? Math.min(...signals) : undefined

  return (
    <>
      <PageHeader title="Network" subtitle={`${online} of ${devices.length} devices online${weakest !== undefined ? ` · weakest Wi-Fi ${Math.round(weakest)} dBm` : ''}`} />
      <section className="glass net-table" aria-label="Devices on the network">
        <div className="net-row head" role="row">
          <span>Device</span>
          <span>Room</span>
          <span>IP / topic</span>
          <span>Wi-Fi</span>
          <span>Uptime</span>
          <span>Last seen</span>
          <span>Status</span>
        </div>
        {devices.map((d) => {
          const id = d.descriptor.id
          const up = uptimeSeconds(d)
          return (
            <button key={id} type="button" className="net-row" onClick={() => onOpen(id)} aria-label={`Open ${displayName(home, id)}`}>
              <span className="net-name">
                <strong>{displayName(home, id)}</strong>
                <span className="muted">{protocolLabel(d.descriptor)}{d.descriptor.model ? ` · ${d.descriptor.model}` : ''}</span>
              </span>
              <span>{rooms[home.config.devices[id]?.roomId ?? ''] ?? <span className="muted">–</span>}</span>
              <span className="mono">{d.descriptor.metadata.ip ?? d.descriptor.metadata.topic ?? '–'}</span>
              <span>{d.online ? <SignalBars dbm={wifiSignal(d)} /> : <span className="muted">–</span>}</span>
              <span>{d.online && up !== undefined ? formatUptime(up) : '–'}</span>
              <span className="muted">{timeAgo(d.lastSeen)}</span>
              <span>
                <span className={`pill ${!d.online ? 'bad' : staleHint(d) ? 'warn' : 'ok'}`} title={staleHint(d)}>
                  {!d.online ? 'Offline' : staleHint(d) ? 'Quiet' : 'Online'}
                </span>
                {staleHint(d) && <small className="stale-hint">{staleHint(d)}</small>}
              </span>
            </button>
          )
        })}
      </section>
      <Traffic home={home} devices={devices} onOpen={onOpen} />
    </>
  )
}

function Traffic({ home, devices, onOpen }: { home: HomeState; devices: DeviceSnapshot[]; onOpen: (id: string) => void }) {
  const [paused, setPaused] = useState(false)
  const [hideDiscovery, setHideDiscovery] = useState(true)
  const [query, setQuery] = useState('')
  const { messages, error, clear } = useMqttTraffic(paused)

  const rows = useMemo(() => {
    const q = query.trim().toLowerCase()
    return messages
      .filter((m) => !(hideDiscovery && isDiscovery(m.topic)))
      .map((m) => ({ m, device: deviceForTopic(devices, m.topic) }))
      .filter(({ m, device }) => !q || m.topic.toLowerCase().includes(q) || m.payload.toLowerCase().includes(q) || (device && displayName(home, device.descriptor.id).toLowerCase().includes(q)))
      .reverse()
      .slice(0, 200)
  }, [messages, hideDiscovery, query, devices, home])

  return (
    <section className="glass panel traffic" aria-label="MQTT traffic">
      <div className="section-head">
        <h2>
          <Icon name="activity" size={18} /> Live MQTT traffic
        </h2>
        <div className="traffic-tools">
          <label className="search glass-inset">
            <Icon name="search" size={16} />
            <input aria-label="Filter traffic" placeholder="Filter by device, topic or payload" value={query} onChange={(e) => setQuery(e.target.value)} />
          </label>
          <label className="check">
            <input type="checkbox" checked={hideDiscovery} onChange={(e) => setHideDiscovery(e.target.checked)} /> Hide discovery
          </label>
          <button type="button" className="btn small" onClick={() => setPaused((p) => !p)} aria-pressed={paused}>
            {paused ? 'Resume' : 'Pause'}
          </button>
          <button type="button" className="btn small ghost" onClick={clear}>
            Clear
          </button>
        </div>
      </div>
      {error && <p className="banner warn">Traffic isn’t available: {error}</p>}
      <div className="traffic-list" role="log" aria-label="Messages">
        {rows.length === 0 && <p className="muted pad">{paused ? 'Paused.' : 'Waiting for messages…'}</p>}
        {rows.map(({ m, device }) => (
          <TrafficRow key={m.seq} m={m} name={device ? displayName(home, device.descriptor.id) : undefined} onOpen={device ? () => onOpen(device.descriptor.id) : undefined} />
        ))}
      </div>
    </section>
  )
}

function TrafficRow({ m, name, onOpen }: { m: MqttTrafficEntry; name?: string; onOpen?: () => void }) {
  return (
    <div className={`traffic-row ${m.direction}`}>
      <time className="muted">{formatTime(m.time, true)}</time>
      <span className={`dir ${m.direction}`} title={m.direction === 'in' ? 'Received by the hub' : 'Sent by the hub'}>
        {m.direction === 'in' ? '←' : '→'}
      </span>
      {onOpen ? (
        <button type="button" className="link-btn traffic-device" onClick={onOpen}>
          {name}
        </button>
      ) : (
        <span className="muted traffic-device">–</span>
      )}
      <span className="mono traffic-topic">
        {m.topic}
        {m.retained && <span className="pill">retained</span>}
      </span>
      <span className="mono traffic-payload">{m.payload}</span>
    </div>
  )
}
