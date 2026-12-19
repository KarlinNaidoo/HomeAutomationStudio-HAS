import { useState } from 'react'
import { api } from '../lib/api'
import { PromptDialog } from './PromptDialog'
import type { DeviceView, WorldView } from '../lib/types'
import { STAGE_LABEL, deviceIcon, stageTone } from '../lib/format'
import { stackedRooms } from '../lib/rooms'
import { useNarrow } from '../lib/useNarrow'

export function HouseMap({ world, selectedDevice, selectedRoom, onSelectDevice, onSelectRoom, run }: {
  world: WorldView
  selectedDevice?: string
  selectedRoom?: string
  onSelectDevice: (id: string) => void
  onSelectRoom: (id: string) => void
  run: (p: Promise<unknown>) => void
}) {
  const cols = Math.max(12, ...world.rooms.map((r) => r.config.x + r.config.w))
  const rows = Math.max(8, ...world.rooms.map((r) => r.config.y + r.config.h))
  const night = world.daylight <= 0
  const [asking, setAsking] = useState(false)
  // Phones: a stacked list of full-width room cards instead of floor-plan proportions, which squeeze names and chips.
  const stacked = useNarrow('(max-width: 640px)')

  const addRoom = (name: string) => {
    const used = new Set(world.rooms.flatMap((r) => cells(r.config.x, r.config.y, r.config.w, r.config.h)))
    let spot = { x: 0, y: rows }
    outer: for (let y = 0; y <= rows; y++) for (let x = 0; x <= cols - 3; x++) {
      if (cells(x, y, 3, 2).every((c) => !used.has(c))) { spot = { x, y }; break outer }
    }
    run(api.addRoom({ name, x: spot.x, y: spot.y, w: 3, h: 2, signal: -65, insulation: 0.6, windowLux: 300 }))
  }

  return (
    <div className={`panel glass house ${night ? 'night' : 'day'}`}>
      <div className="panel-head">
        <h3>House</h3>
        <span className="muted small">Click a room for its climate, a chip for its device.</span>
        <button className="btn small ghost" onClick={() => setAsking(true)}>＋ Room</button>
      </div>
      <div className={`floorplan ${stacked ? 'stacked' : ''}`}
        style={stacked ? undefined : { gridTemplateColumns: `repeat(${cols}, 1fr)`, gridTemplateRows: `repeat(${rows}, minmax(54px, auto))` }}>
        {(stacked ? stackedRooms(world.rooms) : world.rooms).map((r) => {
          const devices = world.devices.filter((d) => d.config.roomId === r.config.id)
          const glow = Math.min(1, r.lux / 500)
          // Rows grow to fit the chips; very full rooms show the first few (selected one always) and a "+N more" chip.
          const cap = stacked ? Math.max(6, devices.length) : Math.max(3, r.config.w * r.config.h * 2)
          let shown = devices.length > cap + 1 ? devices.slice(0, cap) : devices
          const sel = devices.find((d) => d.id === selectedDevice)
          if (sel && !shown.includes(sel)) shown = [...shown.slice(0, cap - 1), sel]
          const hidden = devices.length - shown.length
          return (
            <div
              key={r.config.id}
              className={`room ${r.config.outdoor ? 'outdoor' : ''} ${selectedRoom === r.config.id ? 'selected' : ''} ${r.motion ? 'motion' : ''}`}
              style={stacked ? { ['--glow' as string]: glow } : { gridColumn: `${r.config.x + 1} / span ${r.config.w}`, gridRow: `${r.config.y + 1} / span ${r.config.h}`, ['--glow' as string]: glow }}
              onClick={() => onSelectRoom(r.config.id)}
            >
              <div className="room-head">
                <span className="room-name" title={r.config.name}>{r.config.name}</span>
                <span className="room-climate">{r.temperature.toFixed(1)}° · {Math.round(r.humidity)}%</span>
              </div>
              <div className="room-people" aria-label={`${r.occupants.length} people`}>
                {r.occupants.map((p) => <span key={p} className="person" title={p}>{p[0]}</span>)}
              </div>
              <div className="chips">
                {shown.map((d) => (
                  <DeviceChip key={d.id} d={d} world={world} selected={selectedDevice === d.id} onClick={(e) => { e.stopPropagation(); onSelectDevice(d.id) }} />
                ))}
                {hidden > 0 && (
                  <button className="chip more" title={devices.filter((d) => !shown.includes(d)).map((d) => d.config.name).join(', ')}
                    onClick={(e) => { e.stopPropagation(); onSelectRoom(r.config.id) }}>+{hidden} more</button>
                )}
              </div>
              <span className="room-lux muted small">{Math.round(r.lux)} lx</span>
            </div>
          )
        })}
      </div>
      {asking && (
        <PromptDialog title="Add a room" label="Room name" placeholder="e.g. Study" confirmLabel="Add room"
          onCancel={() => setAsking(false)} onConfirm={(name) => { setAsking(false); addRoom(name) }} />
      )}
    </div>
  )
}

function DeviceChip({ d, world, selected, onClick }: { d: DeviceView; world: WorldView; selected: boolean; onClick: (e: React.MouseEvent) => void }) {
  const tone = stageTone(d.stage)
  const light = Object.values(d.readings).find((v): v is { on: boolean; color: string } => typeof v === 'object' && v !== null && 'on' in v)
  const geyser = world.geysers[d.id]
  const style = light?.on ? { ['--led' as string]: light.color } : undefined
  return (
    <button className={`chip tone-${tone} ${selected ? 'selected' : ''} ${light?.on ? 'lit' : ''}`} style={style} onClick={onClick}
      title={`${d.config.name}: ${STAGE_LABEL[d.stage]}${d.stageDetail ? ` (${d.stageDetail})` : ''}`}>
      <span className="chip-icon" aria-hidden>{deviceIcon(d)}</span>
      <span className="chip-name">{d.config.name}</span>
      {geyser && <span className={`chip-extra ${geyser.heating ? 'hot' : ''}`}>{geyser.waterTemp.toFixed(0)}°</span>}
      <span className={`dot tone-${tone}`} aria-hidden />
      {d.hub?.discovered && <span className="hub-tick" title="Discovered by the hub">✓</span>}
    </button>
  )
}

function cells(x: number, y: number, w: number, h: number) {
  const out: string[] = []
  for (let i = x; i < x + w; i++) for (let j = y; j < y + h; j++) out.push(`${i},${j}`)
  return out
}
