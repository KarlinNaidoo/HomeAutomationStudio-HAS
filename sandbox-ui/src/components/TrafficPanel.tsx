import { useState } from 'react'
import type { WorldView } from '../lib/types'
import type { Live, Packet } from '../lib/useWorld'
import { fmtSimClock } from '../lib/format'

/** MQTT sniffer: every packet between the virtual devices and the hub's broker. */
export function TrafficPanel({ live, world, focusDevice, onSelectDevice }: { live: Live; world: WorldView; focusDevice?: string; onSelectDevice: (id: string) => void }) {
  const [onlyFocus, setOnlyFocus] = useState(true)
  const [filter, setFilter] = useState('')
  const [hideDiscovery, setHideDiscovery] = useState(false)
  const [open, setOpen] = useState<number | null>(null)
  const names = Object.fromEntries(world.devices.map((d) => [d.id, d.config.name]))
  let packets = live.packets
  if (onlyFocus && focusDevice) packets = packets.filter((p) => p.deviceId === focusDevice)
  if (hideDiscovery) packets = packets.filter((p) => !p.topic.startsWith('homeassistant/') && !p.topic.startsWith('tasmota/discovery'))
  if (filter) packets = packets.filter((p) => (p.topic + p.payload).toLowerCase().includes(filter.toLowerCase()))
  const shown = packets.slice(-150).reverse()
  // House-clock times when the sandbox sends them (same clock as the header); otherwise say these are real times.
  const simClock = shown.length === 0 || shown.some((p) => p.simAt)

  return (
    <div className="panel glass traffic">
      <div className="panel-head">
        <h3>MQTT traffic <span className="count">{live.packets.length}</span></h3>
        <span className="muted small" title={simClock ? 'Times are on the house clock, like the header' : 'This sandbox sends no house-clock time for packets, so these are your real clock times'}>
          {simClock ? 'house time' : 'real time'}
        </span>
        <input placeholder="Filter topic or payload" value={filter} onChange={(e) => setFilter(e.target.value)} aria-label="Filter MQTT traffic" />
        <label className="small check"><input type="checkbox" checked={hideDiscovery} onChange={(e) => setHideDiscovery(e.target.checked)} /> Hide discovery</label>
        {focusDevice && <label className="small check"><input type="checkbox" checked={onlyFocus} onChange={(e) => setOnlyFocus(e.target.checked)} /> Only {names[focusDevice]}</label>}
      </div>
      <div className="packets">
        {shown.length === 0 && <p className="muted small pad">No packets yet.</p>}
        {shown.map((p) => (
          <div key={p.seq} className={`packet ${p.outbound ? 'out' : 'in'} ${open === p.seq ? 'open' : ''}`} onClick={() => setOpen(open === p.seq ? null : p.seq)}>
            <span className="dir" title={p.outbound ? 'Device → broker' : 'Broker → device (command)'}>{p.outbound ? '↑' : '↓'}</span>
            <span className="time mono small">{packetTime(p)}</span>
            <button className="who small" onClick={(e) => { e.stopPropagation(); onSelectDevice(p.deviceId) }}>{names[p.deviceId] ?? p.deviceId}</button>
            <span className="topic mono"><span className="topic-text">{p.topic}</span>{p.retain && <span className="badge-retained" title="Retained: the broker keeps this message and hands it to every new subscriber">retained</span>}</span>
            <span className="payload mono">{p.payload === '' ? '(empty: remove)' : open === p.seq ? pretty(p.payload) : p.payload}</span>
          </div>
        ))}
      </div>
    </div>
  )
}

/** A packet's time: house clock when known, else real local time. */
export function packetTime(p: Pick<Packet, 'at' | 'simAt'>) {
  if (p.simAt) return fmtSimClock(p.simAt)
  const d = new Date(p.at)
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleTimeString('en-ZA', { hour12: false })
}

function pretty(s: string) {
  try { return JSON.stringify(JSON.parse(s), null, 2) } catch { return s }
}
