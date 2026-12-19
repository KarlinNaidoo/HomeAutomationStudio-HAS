import { useRef, useState } from 'react'

/**
 * Single-series line chart with a hover crosshair and tooltip. One series per chart (never two y-axes).
 * `stepMinutes` is the spacing of points in simulated time, used to label the hover position.
 */
export function LineChart({ values, unit, color = 'var(--series-1)', label, stepMinutes = 5, height = 120, decimals = 1, sim = true }: {
  values: number[]
  unit: string
  color?: string
  label: string
  stepMinutes?: number
  height?: number
  decimals?: number
  /** Whether the time axis is simulated time (house clock) or real time. */
  sim?: boolean
}) {
  const ref = useRef<SVGSVGElement>(null)
  const [hover, setHover] = useState<number | null>(null)
  if (values.length < 2) return <div className="chart-empty muted small">Collecting {label.toLowerCase()}…</div>

  const width = 360
  const pad = { l: 34, r: 8, t: 10, b: 18 }
  const min = Math.min(...values)
  const max = Math.max(...values)
  const span = max - min || 1
  const lo = min - span * 0.1
  const hi = max + span * 0.1
  const x = (i: number) => pad.l + (i / (values.length - 1)) * (width - pad.l - pad.r)
  const y = (v: number) => pad.t + (1 - (v - lo) / (hi - lo)) * (height - pad.t - pad.b)
  const path = values.map((v, i) => `${i ? 'L' : 'M'}${x(i).toFixed(1)},${y(v).toFixed(1)}`).join('')
  const area = `${path}L${x(values.length - 1)},${height - pad.b}L${x(0)},${height - pad.b}Z`
  const last = values[values.length - 1]

  const onMove = (e: React.PointerEvent) => {
    const rect = ref.current!.getBoundingClientRect()
    const px = ((e.clientX - rect.left) / rect.width) * width
    const i = Math.round(((px - pad.l) / (width - pad.l - pad.r)) * (values.length - 1))
    setHover(Math.max(0, Math.min(values.length - 1, i)))
  }

  const hv = hover !== null ? values[hover] : null
  const ago = hover !== null ? ((values.length - 1 - hover) * stepMinutes) : 0
  return (
    <figure className="chart">
      <figcaption>
        <span>{label}</span>
        <strong>{(hv ?? last).toFixed(decimals)} {unit}</strong>
        <span className="muted small">{hover !== null ? (ago === 0 ? 'now' : `${fmtAgo(ago)} ago`) : `last ${fmtAgo((values.length - 1) * stepMinutes)}${sim ? ' (house time)' : ''}`}</span>
      </figcaption>
      <svg ref={ref} viewBox={`0 0 ${width} ${height}`} role="img" aria-label={`${label} over the last ${fmtAgo((values.length - 1) * stepMinutes)}`}
        onPointerMove={onMove} onPointerLeave={() => setHover(null)}>
        {[lo + (hi - lo) * 0.15, (lo + hi) / 2, hi - (hi - lo) * 0.15].map((g) => (
          <g key={g}>
            <line x1={pad.l} x2={width - pad.r} y1={y(g)} y2={y(g)} className="grid" />
            <text x={pad.l - 6} y={y(g) + 3} className="axis" textAnchor="end">{g.toFixed(span < 3 ? 1 : 0)}</text>
          </g>
        ))}
        <path d={area} fill={color} opacity={0.12} />
        <path d={path} fill="none" stroke={color} strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
        {hover !== null && hv !== null && (
          <g>
            <line x1={x(hover)} x2={x(hover)} y1={pad.t} y2={height - pad.b} className="crosshair" />
            <circle cx={x(hover)} cy={y(hv)} r={4} fill={color} stroke="var(--surface)" strokeWidth={2} />
          </g>
        )}
        <text x={pad.l} y={height - 4} className="axis">−{fmtAgo((values.length - 1) * stepMinutes)}</text>
        <text x={width - pad.r} y={height - 4} className="axis" textAnchor="end">now</text>
      </svg>
    </figure>
  )
}

function fmtAgo(minutes: number) {
  if (minutes < 1) return `${Math.round(minutes * 60)} s`
  if (minutes < 60) return `${Math.round(minutes)} min`
  const h = Math.floor(minutes / 60)
  const m = Math.round(minutes % 60)
  return m ? `${h} h ${m} min` : `${h} h`
}

/** Rolling history for a live value (kept in the browser, real-time). */
export function pushHistory(map: Map<string, number[]>, key: string, value: number, cap = 120) {
  const arr = map.get(key) ?? []
  arr.push(value)
  if (arr.length > cap) arr.splice(0, arr.length - cap)
  map.set(key, arr)
  return arr
}
