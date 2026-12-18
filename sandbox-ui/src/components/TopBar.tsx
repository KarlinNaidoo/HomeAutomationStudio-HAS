import { api } from '../lib/api'
import type { WorldView } from '../lib/types'
import { formatSimTime } from '../lib/format'

const SPEEDS = [1, 10, 60, 600]

export function TopBar({ world, connected, onAdd, run }: { world: WorldView; connected: boolean; onAdd: () => void; run: (p: Promise<unknown>) => void }) {
  const online = world.devices.filter((d) => d.stage === 'Online').length
  const discovered = world.devices.filter((d) => d.hub?.discovered).length
  const { day, time } = formatSimTime(world.simTime)
  const hub = world.hub
  return (
    <header className="topbar glass">
      <div className="brand">
        <span className="brand-mark" aria-hidden>◈</span>
        <div>
          <strong>HAS Sandbox</strong>
          <span className="muted small">Device simulation world</span>
        </div>
      </div>

      <div className="clock">
        <span className="clock-time">{time}</span>
        <span className="muted small">{day} · {world.daylight > 0 ? '☀' : '☾'} {world.outdoor.toFixed(1)} °C outside</span>
      </div>

      <div className="speed" role="group" aria-label="Simulation speed">
        <button className={`seg ${world.paused ? 'on' : ''}`} onClick={() => run(api.sim({ paused: !world.paused }))} title="Pause physics">
          {world.paused ? '▶' : '❚❚'}
        </button>
        {SPEEDS.map((s) => (
          <button key={s} className={`seg ${!world.paused && world.speed === s ? 'on' : ''}`} onClick={() => run(api.sim({ speed: s, paused: false }))}>
            {s === 1 ? 'Real time' : `${s}×`}
          </button>
        ))}
      </div>

      <div className="stats">
        <Stat label="Devices online" value={`${online}/${world.devices.length}`} />
        <Stat label="Seen by hub" value={hub.hubReachable ? `${discovered}/${world.devices.length}` : '—'} />
      </div>

      <div className="hub-pills">
        <span className={`pill ${connected ? 'ok' : 'bad'}`}>{connected ? 'Live' : 'Reconnecting'}</span>
        <span className={`pill ${hub.hubReachable ? 'ok' : 'bad'}`} title={hub.error ?? ''}>Hub {hub.hubReachable ? 'connected' : 'unreachable'}</span>
        <span className={`pill ${hub.analyticsReachable ? 'ok' : 'warn'}`}>Storage {hub.analyticsReachable ? 'recording' : 'not confirmed'}</span>
        <a className="btn ghost" href={world.hubUrl} target="_blank" rel="noreferrer">Open hub ↗</a>
        <button className="btn primary" onClick={onAdd}>＋ Build device</button>
      </div>
    </header>
  )
}

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="stat">
      <span className="stat-value">{value}</span>
      <span className="muted small">{label}</span>
    </div>
  )
}
