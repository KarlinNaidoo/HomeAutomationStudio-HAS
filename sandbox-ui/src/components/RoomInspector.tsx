import { useState } from 'react'
import { api } from '../lib/api'
import { ConfirmDialog } from './ConfirmDialog'
import { PromptDialog } from './PromptDialog'
import { hubRoomFor } from '../lib/rooms'
import type { RoomView, WorldView } from '../lib/types'
import { STAGE_LABEL, deviceIcon, stageTone } from '../lib/format'
import { LineChart } from './LineChart'

export function RoomInspector({ room: r, world, run, onSelectDevice, onAddDevice, onClose }: {
  room: RoomView
  world: WorldView
  run: (p: Promise<unknown>) => void
  onSelectDevice: (id: string) => void
  onAddDevice: () => void
  onClose: () => void
}) {
  const [askRemove, setAskRemove] = useState(false)
  const [askRename, setAskRename] = useState(false)
  const hubRoom = hubRoomFor(r.config)
  const devices = world.devices.filter((d) => d.config.roomId === r.config.id)
  const patch = (p: Partial<typeof r.config>) => run(api.updateRoom(r.config.id, p))
  return (
    <div className="panel glass inspector">
      <div className="inspector-head">
        <div>
          <div className="eyebrow">{r.config.outdoor ? 'Outdoor area' : 'Room'}</div>
          <h2>{r.config.name}</h2>
          {hubRoom && hubRoom.name.toLowerCase() !== r.config.name.toLowerCase() && <p className="muted small">The hub&apos;s matching room is <strong>{hubRoom.name}</strong>.</p>}
          <div className="meta">
            <span className="pill">{r.occupants.length ? `${r.occupants.join(', ')} here` : 'Empty'}</span>
            {r.motion && <span className="pill tone-warn">Movement</span>}
          </div>
        </div>
        <button className="btn icon ghost" onClick={onClose} aria-label="Close">✕</button>
      </div>

      <div className="kpis">
        <Kpi label="Temperature" value={`${r.temperature.toFixed(1)} °C`} />
        <Kpi label="Humidity" value={`${r.humidity.toFixed(0)} %`} />
        <Kpi label="Light" value={`${Math.round(r.lux)} lx`} />
        {r.config.outdoor && <Kpi label="Soil" value={`${r.soil.toFixed(0)} %`} />}
      </div>

      <LineChart values={r.tempHistory} unit="°C" label="Temperature" color="var(--series-1)" />
      <LineChart values={r.humidityHistory} unit="%" label="Humidity" color="var(--series-2)" decimals={0} />

      <div className="actions">
        <button className="btn primary" onClick={() => run(api.walk(r.config.id))}>🚶 Someone walks in</button>
        <button className="btn" onClick={onAddDevice}>＋ Device here</button>
      </div>

      <h3>Devices</h3>
      <ul className="table-list">
        {devices.map((d) => (
          <li key={d.id} className="clickable" onClick={() => onSelectDevice(d.id)}>
            <span>{deviceIcon(d)} {d.config.name}</span>
            <span className={`pill tone-${stageTone(d.stage)}`}>{STAGE_LABEL[d.stage]}</span>
          </li>
        ))}
        {devices.length === 0 && <li className="muted small">No devices yet.</li>}
      </ul>

      <h3>Room physics</h3>
      <label className="field">
        <span>Wi-Fi signal here: {r.config.signal} dBm <span className="muted small">(walls between the room and the router)</span></span>
        <input type="range" min={-95} max={-35} value={r.config.signal} onChange={(e) => patch({ signal: +e.target.value })} />
      </label>
      {!r.config.outdoor && (
        <label className="field">
          <span>Insulation: {Math.round(r.config.insulation * 100)}%</span>
          <input type="range" min={0} max={100} value={Math.round(r.config.insulation * 100)} onChange={(e) => patch({ insulation: +e.target.value / 100 })} />
        </label>
      )}
      <label className="field">
        <span>Daylight at noon: {r.config.windowLux} lx</span>
        <input type="range" min={0} max={r.config.outdoor ? 100000 : 2000} step={10} value={r.config.windowLux} onChange={(e) => patch({ windowLux: +e.target.value })} />
      </label>
      <div className="row">
        <button className="btn small ghost" onClick={() => setAskRename(true)}>Rename</button>
        <button className="btn small ghost danger" onClick={() => setAskRemove(true)}>Remove room</button>
      </div>
      {askRename && (
        <PromptDialog title="Rename room" label="Room name" initial={r.config.name} confirmLabel="Rename"
          onCancel={() => setAskRename(false)} onConfirm={(n) => { setAskRename(false); if (n !== r.config.name) patch({ name: n }) }} />
      )}
      {askRemove && (
        <ConfirmDialog title={`Remove ${r.config.name}?`} confirmLabel="Remove room" danger
          onCancel={() => setAskRemove(false)} onConfirm={() => { setAskRemove(false); run(api.removeRoom(r.config.id)); onClose() }}>
          <p className="muted">The room disappears from the house plan.</p>
        </ConfirmDialog>
      )}
    </div>
  )
}

function Kpi({ label, value }: { label: string; value: string }) {
  return (
    <div className="kpi">
      <span className="kpi-value">{value}</span>
      <span className="muted small">{label}</span>
    </div>
  )
}
