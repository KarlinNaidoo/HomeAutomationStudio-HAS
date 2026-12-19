import { useEffect, useRef, useState } from 'react'
import { api } from './lib/api'
import type { Catalog, DeviceView } from './lib/types'
import { useWorld } from './lib/useWorld'
import { TopBar } from './components/TopBar'
import { NetworkPanel } from './components/NetworkPanel'
import { HouseMap } from './components/HouseMap'
import { DeviceInspector, Design } from './components/DeviceInspector'
import { RoomInspector } from './components/RoomInspector'
import { TrafficPanel } from './components/TrafficPanel'
import { DeviceBuilder } from './components/DeviceBuilder'

type Selection = { kind: 'device'; id: string } | { kind: 'room'; id: string } | null

export default function App() {
  const live = useWorld()
  const { world } = live
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [selection, setSelection] = useState<Selection>(null)
  const [builder, setBuilder] = useState<{ device?: DeviceView; roomId?: string } | null>(null)
  const [toast, setToast] = useState<string | null>(null)
  const [expanded, setExpanded] = useState<string | null>(null)
  const inspectorRef = useRef<HTMLElement>(null)
  const [focusTick, setFocusTick] = useState(0)
  // A device just built: scroll its panel into view once the world shows it (it can take a tick to arrive).
  const [revealId, setRevealId] = useState<string | null>(null)

  // On narrow screens the inspector sits below the house: bring it into view when something is picked.
  const select = (sel: Selection) => { setSelection(sel); if (sel) setFocusTick((n) => n + 1) }
  useEffect(() => {
    if (!focusTick || !window.matchMedia?.('(max-width: 1100px)').matches) return
    const t = setTimeout(() => inspectorRef.current?.scrollIntoView({ block: 'start' }), 30)
    return () => clearTimeout(t)
  }, [focusTick])

  const revealReady = !!revealId && !!live.world?.devices.some((d) => d.id === revealId)
  useEffect(() => {
    if (!revealReady) return
    const t = setTimeout(() => {
      const el = inspectorRef.current
      el?.scrollTo?.({ top: 0 })
      el?.scrollIntoView?.({ block: 'start', behavior: 'smooth' })
      setRevealId(null)
    }, 50)
    return () => clearTimeout(t)
  }, [revealReady])

  useEffect(() => {
    api.catalog().then(setCatalog).catch((e) => setToast(String(e)))
  }, [])

  useEffect(() => {
    if (!toast) return
    const t = setTimeout(() => setToast(null), 4000)
    return () => clearTimeout(t)
  }, [toast])

  const run = (p: Promise<unknown>) => p.catch((e: Error) => setToast(e.message))

  if (!world) {
    return (
      <div className="boot-screen">
        <div className="boot-orb" />
        <p>{live.connected ? 'Building the world…' : 'Connecting to the sandbox…'}</p>
      </div>
    )
  }

  const device = selection?.kind === 'device' ? world.devices.find((d) => d.id === selection.id) : undefined
  const room = selection?.kind === 'room' ? world.rooms.find((r) => r.config.id === selection.id) : undefined

  return (
    <div className="app">
      <div className="aurora" aria-hidden />
      <TopBar world={world} connected={live.connected} onAdd={() => setBuilder({})} run={run} />
      <main className="layout">
        <aside className="col-left">
          <NetworkPanel world={world} run={run} onSelectDevice={(id) => select({ kind: 'device', id })} />
        </aside>
        <section className="col-center">
          <HouseMap
            world={world}
            selectedDevice={device?.id}
            selectedRoom={room?.config.id}
            onSelectDevice={(id) => select({ kind: 'device', id })}
            onSelectRoom={(id) => select({ kind: 'room', id })}
            run={run}
          />
          <TrafficPanel live={live} world={world} focusDevice={device?.id} onSelectDevice={(id) => select({ kind: 'device', id })} />
        </section>
        <aside className="col-right" ref={inspectorRef}>
          {device ? (
            <DeviceInspector
              key={device.id}
              device={device}
              world={world}
              catalog={catalog}
              onExpand={() => setExpanded(device.id)}
              serial={live.serial[device.id] ?? []}
              version={live.version}
              run={run}
              onEdit={() => setBuilder({ device })}
              onClose={() => setSelection(null)}
            />
          ) : room ? (
            <RoomInspector key={room.config.id} room={room} world={world} run={run}
              onSelectDevice={(id) => select({ kind: 'device', id })}
              onAddDevice={() => setBuilder({ roomId: room.config.id })}
              onClose={() => setSelection(null)} />
          ) : (
            <Welcome onAdd={() => setBuilder({})} />
          )}
        </aside>
      </main>
      {builder && catalog && (
        <DeviceBuilder
          catalog={catalog}
          world={world}
          device={builder.device}
          roomId={builder.roomId}
          onClose={() => setBuilder(null)}
          onSaved={(id) => { const isNew = !builder.device; setBuilder(null); select({ kind: 'device', id }); if (isNew) setRevealId(id) }}
        />
      )}
      {expanded && catalog && world.devices.find((x) => x.id === expanded) && (
        <div className="modal-backdrop" onClick={() => setExpanded(null)}>
          <div className="modal glass design-full" role="dialog" aria-label="Design" onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h2>{world.devices.find((x) => x.id === expanded)!.config.name} · design</h2>
              <button className="btn icon ghost" onClick={() => setExpanded(null)} aria-label="Close">✕</button>
            </div>
            <div className="design-full-body">
              <Design d={world.devices.find((x) => x.id === expanded)!} catalog={catalog} initial="schematic" />
            </div>
          </div>
        </div>
      )}
      {toast && <div className="toast glass" role="alert">{toast}</div>}
    </div>
  )
}

function Welcome({ onAdd }: { onAdd: () => void }) {
  return (
    <div className="panel glass welcome">
      <h2>Your virtual house</h2>
      <p>Every device here runs the real protocol of its firmware against the hub&apos;s MQTT broker. The hub can&apos;t tell them from real hardware.</p>
      <ol>
        <li>Click a device chip to watch it boot, join Wi-Fi and get discovered.</li>
        <li>Click a room to see its climate and send someone walking in.</li>
        <li>Pull the plug on the router or the broker on the left and watch devices recover.</li>
        <li>Build your own device from a board and parts. You get the ESPHome YAML to flash later.</li>
      </ol>
      <button className="btn primary" onClick={onAdd}>Build a device</button>
    </div>
  )
}
