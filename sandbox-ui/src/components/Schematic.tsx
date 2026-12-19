import { useCallback, useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import type { Schematic as SchematicModel, SchematicBlock, SchematicLink, StripPlan } from '../lib/types'
import { railColor } from '../lib/circuit'

const TITLE_H = 44
const ROW = 20
const GAP = 86
const TOP = 70

export interface Placed { block: SchematicBlock; x: number; y: number; w: number; h: number }

/** Lays the schematic out: power column, controller, then parts, with an orthogonal routing channel for signals. */
export function layoutSchematic(model: SchematicModel) {
  const blocks = model.blocks.filter((b) => b.kind !== 'ic')
  const signals = (b: SchematicBlock) => b.pins.filter((p) => p.kind === 'signal')
  const height = (b: SchematicBlock) => Math.max(b.kind === 'strip' ? 96 : 66, TITLE_H + signals(b).length * ROW + 10)
  const links = model.links.filter((l) => blocks.some((b) => b.ref === l.fromRef) && blocks.some((b) => b.ref === l.toRef))
  const colX = [30, 290]
  const mcuW = 210
  const channel0 = colX[1] + mcuW + 26
  const partsX = channel0 + links.length * 12 + 190
  const placed: Placed[] = []
  const colY = [TOP, TOP, TOP]
  for (const b of blocks) {
    const col = b.kind === 'supply' || b.kind === 'regulator' ? 0 : b.kind === 'mcu' ? 1 : 2
    const x = col === 0 ? colX[0] : col === 1 ? colX[1] : partsX
    const w = col === 0 ? 200 : col === 1 ? mcuW : b.kind === 'strip' ? 320 : 220
    const h = height(b)
    placed.push({ block: b, x, y: colY[col], w, h })
    colY[col] += h + GAP
  }
  // Order the controller's signal pins by where their part sits, so wires don't cross.
  const order = new Map<string, number>()
  for (const l of links) {
    const target = placed.find((p) => p.block.ref === l.toRef)
    if (target && !order.has(`${l.fromRef}.${l.fromPin}`)) order.set(`${l.fromRef}.${l.fromPin}`, target.y + pinOffset(target, l.toPin))
  }
  for (const p of placed.filter((x) => x.block.kind === 'mcu')) {
    const sig = p.block.pins.filter((x) => x.kind === 'signal')
      .sort((a, b) => (order.get(`${p.block.ref}.${a.name}`) ?? 1e9) - (order.get(`${p.block.ref}.${b.name}`) ?? 1e9))
    p.block = { ...p.block, pins: [...p.block.pins.filter((x) => x.kind !== 'signal'), ...sig] }
  }
  links.sort((a, b) => (order.get(`${a.fromRef}.${a.fromPin}`) ?? 0) - (order.get(`${b.fromRef}.${b.fromPin}`) ?? 0))
  const width = Math.max(...placed.map((p) => p.x + p.w)) + 40
  const totalH = Math.max(...colY) - GAP + 50
  return { placed, links, width, height: totalH, channel0 }
}

function pinOffset(p: Placed, name: string) {
  const i = p.block.pins.filter((x) => x.kind === 'signal').findIndex((x) => x.name.toLowerCase() === name.toLowerCase())
  return i < 0 ? p.h / 2 : TITLE_H + i * ROW + 6
}

function pinY(p: Placed, name: string) {
  const i = p.block.pins.filter((x) => x.kind === 'signal').findIndex((x) => x.name.toLowerCase() === name.toLowerCase())
  return i < 0 ? p.y + p.h / 2 : p.y + TITLE_H + i * ROW + 6
}

const ZOOM_MIN = 0.4
const ZOOM_MAX = 4
const clampZoom = (z: number) => Math.min(ZOOM_MAX, Math.max(ZOOM_MIN, Math.round(z * 100) / 100))

export function Schematic({ model, strips }: { model: SchematicModel; strips: StripPlan[] }) {
  const [hover, setHover] = useState<string | null>(null)
  const [zoom, setZoom] = useState(1)
  const [full, setFull] = useState(false)
  const [boxW, setBoxW] = useState(0)
  const canvasRef = useRef<HTMLDivElement>(null)
  const zoomRef = useRef(zoom)
  zoomRef.current = zoom
  const { placed, links, width, height, channel0 } = layoutSchematic(model)
  const railLabel = (net: string) => model.rails.find((r) => r.id === net)
  const byRef = (ref: string) => placed.find((p) => p.block.ref === ref)

  // Base size fits the box (never below 860 px or above natural size); zoom scales from there.
  const baseW = Math.max(Math.min(width, 860), Math.min(width, boxW || width))
  const svgW = baseW * zoom

  /** Zooms around a point of the scroll box (its centre by default), keeping that point still. */
  const zoomTo = useCallback((next: number, cx?: number, cy?: number) => {
    const el = canvasRef.current
    const z0 = zoomRef.current
    const z1 = clampZoom(next)
    if (z1 === z0) return
    if (el) {
      const px = cx ?? el.clientWidth / 2
      const py = cy ?? el.clientHeight / 2
      const ax = (el.scrollLeft + px) / z0
      const ay = (el.scrollTop + py) / z0
      requestAnimationFrame(() => { el.scrollLeft = ax * z1 - px; el.scrollTop = ay * z1 - py })
    }
    setZoom(z1)
  }, [])

  useEffect(() => {
    const el = canvasRef.current
    if (!el) return
    const ro = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(() => setBoxW(el.clientWidth)) : null
    ro?.observe(el)
    setBoxW(el.clientWidth)
    // Ctrl/⌘ + wheel and trackpad pinch (which arrives as ctrl+wheel) zoom; plain wheel still scrolls.
    const onWheel = (e: WheelEvent) => {
      if (!e.ctrlKey && !e.metaKey) return
      e.preventDefault()
      const r = el.getBoundingClientRect()
      zoomTo(zoomRef.current * Math.exp(-e.deltaY * 0.0025), e.clientX - r.left, e.clientY - r.top)
    }
    // Two-finger pinch on touch screens.
    const pts = new Map<number, { x: number; y: number }>()
    let pinch: { d: number; z: number } | null = null
    const dist = () => { const [a, b] = [...pts.values()]; return Math.hypot(a.x - b.x, a.y - b.y) }
    const down = (e: PointerEvent) => {
      if (e.pointerType !== 'touch') return
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY })
      if (pts.size === 2) pinch = { d: dist(), z: zoomRef.current }
    }
    const move = (e: PointerEvent) => {
      if (!pts.has(e.pointerId)) return
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY })
      if (pinch && pts.size === 2 && pinch.d > 0) {
        const [a, b] = [...pts.values()]
        const r = el.getBoundingClientRect()
        zoomTo(pinch.z * (dist() / pinch.d), (a.x + b.x) / 2 - r.left, (a.y + b.y) / 2 - r.top)
      }
    }
    const up = (e: PointerEvent) => { pts.delete(e.pointerId); if (pts.size < 2) pinch = null }
    el.addEventListener('wheel', onWheel, { passive: false })
    el.addEventListener('pointerdown', down)
    el.addEventListener('pointermove', move)
    el.addEventListener('pointerup', up)
    el.addEventListener('pointercancel', up)
    return () => {
      ro?.disconnect()
      el.removeEventListener('wheel', onWheel)
      el.removeEventListener('pointerdown', down)
      el.removeEventListener('pointermove', move)
      el.removeEventListener('pointerup', up)
      el.removeEventListener('pointercancel', up)
    }
  }, [zoomTo, full])

  useEffect(() => {
    if (!full) return
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); setFull(false) } }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [full])

  const body = (
    <div className={`schematic-wrap ${full ? 'fullscreen glass' : ''}`}>
      <div className="schematic-tools" role="toolbar" aria-label="Schematic view">
        <button className="btn small icon" onClick={() => zoomTo(zoom / 1.25)} disabled={zoom <= ZOOM_MIN} aria-label="Zoom out">−</button>
        <button className="btn small" onClick={() => zoomTo(1)} aria-label="Reset zoom" title="Reset zoom (Ctrl + wheel or pinch to zoom)">{Math.round(zoom * 100)}%</button>
        <button className="btn small icon" onClick={() => zoomTo(zoom * 1.25)} disabled={zoom >= ZOOM_MAX} aria-label="Zoom in">＋</button>
        <button className="btn small" onClick={() => setFull(!full)} aria-pressed={full}>{full ? '✕ Exit full screen' : '⤢ Full screen'}</button>
      </div>
      <div className="schematic-canvas" ref={canvasRef}>
        <svg className="schematic" viewBox={`0 0 ${width} ${height}`} style={{ width: svgW, maxWidth: 'none', height: 'auto' }} role="img" aria-label="Electrical schematic">
          <defs>
            <pattern id="sch-grid" width="10" height="10" patternUnits="userSpaceOnUse">
              <path d="M10 0H0V10" fill="none" stroke="rgba(255,255,255,0.035)" strokeWidth="1" />
            </pattern>
          </defs>
          <rect width={width} height={height} fill="url(#sch-grid)" />

          {links.map((l, k) => (
            <SignalWire key={k} link={l} k={k} from={byRef(l.fromRef)!} to={byRef(l.toRef)!} channelX={channel0 + k * 12}
              dim={hover !== null && hover !== l.fromRef && hover !== l.toRef} />
          ))}

          {placed.map((p) => (
            <BlockView key={p.block.ref} p={p} railLabel={railLabel} strip={stripFor(strips, p.block)}
              onHover={setHover} dim={hover !== null && hover !== p.block.ref && hover !== 'U1' && !links.some((l) => (l.fromRef === hover && l.toRef === p.block.ref) || (l.toRef === hover && l.fromRef === p.block.ref))} />
          ))}
        </svg>
      </div>
      <div className="schematic-legend small">
        {model.rails.map((r) => <span key={r.id}><i style={{ background: railColor(r.volts) }} />{r.label}</span>)}
        <span><i style={{ background: '#7cc4ff' }} />signal</span>
        <span className="muted">Power pins use net labels: every flag with the same name is the same wire.</span>
      </div>
    </div>
  )
  // Full screen renders into <body>: glass panels use backdrop-filter, which would trap position: fixed.
  return full ? <>{createPortal(body, document.body)}<p className="muted small pad">Schematic open full screen (Esc to close).</p></> : body
}

function BlockView({ p, railLabel, strip, onHover, dim }: {
  p: Placed
  railLabel: (net: string) => { label: string; volts: number } | undefined
  strip?: StripPlan
  onHover: (ref: string | null) => void
  dim: boolean
}) {
  const b = p.block
  const power = b.pins.filter((x) => x.kind === 'power' || x.kind === 'out')
  const gnd = b.pins.filter((x) => x.kind === 'gnd')
  const sig = b.pins.filter((x) => x.kind === 'signal')
  const sigLeft = b.kind !== 'mcu'
  const fill = b.kind === 'mcu' ? 'rgba(60,120,255,0.14)' : b.kind === 'supply' ? 'rgba(255,170,80,0.12)' : b.kind === 'regulator' ? 'rgba(120,200,255,0.1)' : 'rgba(255,255,255,0.05)'
  // Strips get one power flag per feed point.
  const flags = strip
    ? Array.from({ length: strip.feeds }, (_, i) => ({ name: i === 0 ? `+${strip.volts}V` : `feed ${i + 1}`, net: power[0]?.net ?? '', kind: 'power', at: strip.feedAtM[i] / strip.lengthM }))
    : power.map((x, i) => ({ ...x, at: (i + 0.5) / Math.max(1, power.length) }))
  return (
    <g className={`sch-block ${dim ? 'dim' : ''}`} onMouseEnter={() => onHover(b.ref)} onMouseLeave={() => onHover(null)}>
      <title>{`${b.ref}: ${b.title} (${b.subtitle})`}</title>
      <rect x={p.x} y={p.y} width={p.w} height={p.h} rx={8} fill={fill} stroke="rgba(255,255,255,0.35)" />
      <text x={p.x + 10} y={p.y + 17} className="sch-ref">{b.ref}</text>
      <text x={p.x + 10 + b.ref.length * 8 + 6} y={p.y + 17} className="sch-title">{b.title}</text>
      <text x={p.x + 10} y={p.y + 33} className="sch-sub">{b.subtitle.length > 44 ? b.subtitle.slice(0, 43) + '…' : b.subtitle}</text>

      {flags.map((f, i) => {
        const x = p.x + 14 + f.at * (p.w - 28) + (strip ? 6 : 0)
        const rail = railLabel(f.net)
        const color = railColor(rail?.volts ?? 5)
        return (
          <g key={i}>
            <line x1={x} y1={p.y} x2={x} y2={p.y - (strip ? 34 : 18)} stroke={color} strokeWidth={2} />
            {strip && (
              <>
                <rect x={x - 5} y={p.y - 26} width={10} height={14} rx={2} fill="#1b2030" stroke={color} />
                <text x={x + 9} y={p.y - 16} className="sch-pin">{strip.fuse}</text>
              </>
            )}
            <line x1={x - 9} y1={p.y - (strip ? 34 : 18)} x2={x + 9} y2={p.y - (strip ? 34 : 18)} stroke={color} strokeWidth={2} />
            <text x={x} y={p.y - (strip ? 39 : 23)} textAnchor="middle" className="sch-flag" fill={color}>{rail?.label ?? f.net}</text>
            {!strip && <text x={x + 5} y={p.y - 5} className="sch-pin">{f.name}</text>}
          </g>
        )
      })}

      {gnd.map((_, i) => {
        const x = p.x + p.w - 24 - i * 20
        return (
          <g key={i} stroke="#9aa7bf" strokeWidth={2}>
            <line x1={x} y1={p.y + p.h} x2={x} y2={p.y + p.h + 14} />
            <line x1={x - 9} y1={p.y + p.h + 14} x2={x + 9} y2={p.y + p.h + 14} />
            <line x1={x - 6} y1={p.y + p.h + 18} x2={x + 6} y2={p.y + p.h + 18} />
            <line x1={x - 3} y1={p.y + p.h + 22} x2={x + 3} y2={p.y + p.h + 22} />
          </g>
        )
      })}

      {sig.map((s, i) => {
        const y = p.y + TITLE_H + i * ROW + 6
        return sigLeft ? (
          <g key={s.name}>
            <circle cx={p.x} cy={y} r={3} fill="#7cc4ff" />
            <text x={p.x + 8} y={y + 4} className="sch-pin">{s.name}{s.net && s.net !== '?' ? '' : ' (not wired)'}</text>
          </g>
        ) : (
          <g key={s.name}>
            <circle cx={p.x + p.w} cy={y} r={3} fill="#7cc4ff" />
            <text x={p.x + p.w - 8} y={y + 4} textAnchor="end" className="sch-pin">{s.name}</text>
          </g>
        )
      })}

      {strip && <StripGlyph p={p} strip={strip} />}
    </g>
  )
}

function StripGlyph({ p, strip }: { p: Placed; strip: StripPlan }) {
  const n = Math.min(24, strip.leds)
  const x0 = p.x + 70
  const w = p.w - 84
  const y = p.y + p.h - 24
  return (
    <g>
      <rect x={x0 - 6} y={y - 9} width={w + 12} height={18} rx={3} fill="#10131c" stroke="rgba(255,255,255,0.2)" />
      {Array.from({ length: n }, (_, i) => (
        <rect key={i} x={x0 + (i * w) / n} y={y - 5} width={8} height={10} rx={1.5} fill="#f6f1e6" opacity={0.25 + 0.75 * (1 - (i / n) * (strip.feeds < strip.recommendedFeeds ? 0.7 : 0.1))} />
      ))}
      <text x={p.x + 10} y={y + 4} className="sch-pin">{strip.leds} px</text>
    </g>
  )
}

function SignalWire({ link, k, from, to, channelX, dim }: { link: SchematicLink; k: number; from: Placed; to: Placed; channelX: number; dim: boolean }) {
  const y1 = pinY(from, link.fromPin)
  const y2 = pinY(to, link.toPin)
  const x1 = from.x + from.w
  const x2 = to.x
  const span = x2 - channelX
  const items = link.inline
  const slot = (j: number) => channelX + 30 + ((span - 60) * (j + 0.5)) / Math.max(1, items.length)
  return (
    <g className={`sch-wire ${dim ? 'dim' : ''}`} data-k={k}>
      <title>{`${link.fromPin} → ${link.toRef}.${link.toPin}${link.note ? `\n${link.note}` : ''}`}</title>
      <polyline points={`${x1},${y1} ${channelX},${y1} ${channelX},${y2} ${x2},${y2}`} fill="none" stroke="#7cc4ff" strokeWidth={1.6} />
      <circle cx={x2} cy={y2} r={3} fill="#7cc4ff" />
      {items.map((it, j) => {
        const x = slot(j)
        if (it.kind === 'resistor' || it.kind === 'divider') return <Resistor key={j} x={x} y={y2} label={it.label} />
        if (it.kind === 'ic') return <Buffer key={j} x={x} y={y2} label={it.label} />
        if (it.kind === 'pullup') return <PullUp key={j} x={x} y={y2} label={it.label} />
        return <text key={j} x={x} y={y2 - 6} textAnchor="middle" className="sch-note">{it.label}</text>
      })}
    </g>
  )
}

function Resistor({ x, y, label }: { x: number; y: number; label: string }) {
  const pts = [-15, -11, -7, -3, 1, 5, 9, 13, 15].map((dx, i) => `${x + dx},${y + (i === 0 || i === 8 ? 0 : i % 2 ? -5 : 5)}`).join(' ')
  return (
    <g>
      <rect x={x - 16} y={y - 7} width={32} height={14} fill="#0f1320" />
      <polyline points={pts} fill="none" stroke="#e8ecf5" strokeWidth={1.6} />
      <text x={x} y={y - 10} textAnchor="middle" className="sch-note">{label}</text>
    </g>
  )
}

/** The strip plan for a schematic block: by the block's partId (sequential refs like LED1), else the old ref = part id. */
export function stripFor(strips: StripPlan[], b: SchematicBlock) {
  return strips.find((s) => (b.partId ? s.partId === b.partId : s.partId.toUpperCase() === b.ref))
}

function Buffer({ x, y, label }: { x: number; y: number; label: string }) {
  return (
    <g>
      <polygon points={`${x - 12},${y - 12} ${x - 12},${y + 12} ${x + 12},${y}`} fill="#0f1320" stroke="#e8ecf5" strokeWidth={1.6} />
      <text x={x} y={y - 16} textAnchor="middle" className="sch-note">{label}</text>
      <text x={x} y={y + 24} textAnchor="middle" className="sch-note">3.3→5 V</text>
    </g>
  )
}

function PullUp({ x, y, label }: { x: number; y: number; label: string }) {
  const zig = [0, 4, 8, 12, 16, 20, 24].map((dy, i) => `${x + (i === 0 || i === 6 ? 0 : i % 2 ? -4 : 4)},${y - 6 - dy}`).join(' ')
  return (
    <g>
      <circle cx={x} cy={y} r={2.5} fill="#7cc4ff" />
      <line x1={x} y1={y} x2={x} y2={y - 6} stroke="#e8ecf5" strokeWidth={1.4} />
      <polyline points={zig} fill="none" stroke="#e8ecf5" strokeWidth={1.4} />
      <line x1={x} y1={y - 30} x2={x} y2={y - 38} stroke="#ffa94d" strokeWidth={1.6} />
      <line x1={x - 7} y1={y - 38} x2={x + 7} y2={y - 38} stroke="#ffa94d" strokeWidth={1.6} />
      <text x={x + 9} y={y - 18} className="sch-note">{label}</text>
    </g>
  )
}
