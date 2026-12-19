import { useMemo, useState } from 'react'
import { formatDateTime, formatTime, formatWeekdayDay, zonedParts, zoneOffsetMs } from '../../lib/format'
import { formatTick, niceTicks, useWidth } from './useSize'

export interface Point {
  t: number
  v: number
}

interface Props {
  points: Point[]
  label: string
  formatValue: (v: number) => string
  height?: number
  /** Step interpolation for on/off style series. */
  step?: boolean
  yDomain?: [number, number]
  /** Fixed y-axis ticks (e.g. [0, 1] for on/off series) instead of computed ones. */
  yTicks?: number[]
  /** Label for a y-axis tick; defaults to a plain number. */
  formatYTick?: (v: number) => string
  color?: string
}

const PAD = { top: 12, right: 12, bottom: 24, left: 44 }

/**
 * Single-series time chart: 2px line, 10% area wash, hairline grid, crosshair that snaps to
 * the nearest sample, and a tooltip that leads with the value.
 */
export function LineChart({ points, label, formatValue, height = 200, step, yDomain, yTicks, formatYTick = formatTick, color = 'var(--series-1)' }: Props) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)

  const model = useMemo(() => {
    if (points.length === 0) return null
    const t0 = points[0].t
    const t1 = points[points.length - 1].t === t0 ? t0 + 1 : points[points.length - 1].t
    const vs = points.map((p) => p.v)
    const ticks = yTicks?.length ? yTicks : yDomain ? niceTicks(yDomain[0], yDomain[1]) : niceTicks(Math.min(0, ...vs) < 0 ? Math.min(...vs) : Math.min(...vs), Math.max(...vs))
    const y0 = Math.min(ticks[0], yDomain?.[0] ?? Infinity)
    const y1 = Math.max(ticks[ticks.length - 1], yDomain?.[1] ?? -Infinity)
    const iw = Math.max(10, width - PAD.left - PAD.right)
    const ih = height - PAD.top - PAD.bottom
    const x = (t: number) => PAD.left + ((t - t0) / (t1 - t0)) * iw
    const y = (v: number) => PAD.top + ih - ((v - y0) / (y1 - y0 || 1)) * ih
    let d = ''
    points.forEach((p, i) => {
      const px = x(p.t)
      const py = y(p.v)
      if (i === 0) d += `M${px},${py}`
      else if (step) d += `H${px}V${py}`
      else d += `L${px},${py}`
    })
    const area = `${d}V${y(y0)}H${x(points[0].t)}Z`
    const xTicks = timeTicks(t0, t1, Math.max(2, Math.floor(iw / 90)))
    return { x, y, d, area, ticks, xTicks, y0, iw, ih, span: t1 - t0 }
  }, [points, width, height, step, yDomain, yTicks])

  if (!model) {
    return (
      <div ref={ref} className="chart-empty" style={{ height }}>
        No history yet
      </div>
    )
  }

  const onMove = (e: React.PointerEvent<SVGRectElement>) => {
    const rect = (e.currentTarget.ownerSVGElement as SVGSVGElement).getBoundingClientRect()
    const px = e.clientX - rect.left
    let best = 0
    let bestDist = Infinity
    points.forEach((p, i) => {
      const dist = Math.abs(model.x(p.t) - px)
      if (dist < bestDist) {
        bestDist = dist
        best = i
      }
    })
    setHover(best)
  }

  const hp = hover !== null ? points[hover] : null
  const last = points[points.length - 1]

  return (
    <div ref={ref} className="chart" style={{ height }}>
      <svg width={width} height={height} role="img" aria-label={`${label}, latest ${formatValue(last.v)}`}>
        {model.ticks.map((t) => (
          <g key={t}>
            <line className="grid" x1={PAD.left} x2={PAD.left + model.iw} y1={model.y(t)} y2={model.y(t)} />
            <text className="tick" x={PAD.left - 8} y={model.y(t)} dy="0.32em" textAnchor="end">
              {formatYTick(t)}
            </text>
          </g>
        ))}
        {model.xTicks.map((t) => (
          <text key={t} className="tick" x={model.x(t)} y={height - 6} textAnchor="middle">
            {tickLabel(t, model.span)}
          </text>
        ))}
        <path d={model.area} fill={color} opacity={0.1} />
        <path d={model.d} fill="none" stroke={color} strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
        <circle cx={model.x(last.t)} cy={model.y(last.v)} r={4} fill={color} stroke="var(--chart-surface)" strokeWidth={2} />
        {hp && (
          <g pointerEvents="none">
            <line className="crosshair" x1={model.x(hp.t)} x2={model.x(hp.t)} y1={PAD.top} y2={PAD.top + model.ih} />
            <circle cx={model.x(hp.t)} cy={model.y(hp.v)} r={4.5} fill={color} stroke="var(--chart-surface)" strokeWidth={2} />
          </g>
        )}
        <rect
          x={PAD.left}
          y={0}
          width={model.iw}
          height={height}
          fill="transparent"
          onPointerMove={onMove}
          onPointerLeave={() => setHover(null)}
        />
      </svg>
      {hp && (
        <div
          className="tooltip"
          role="status"
          style={{ left: Math.min(Math.max(model.x(hp.t), 70), width - 70), top: 0 }}
        >
          <strong>{formatValue(hp.v)}</strong>
          <span>
            <i className="key" style={{ background: color }} />
            {label} · {tooltipTime(hp.t, model.span)}
          </span>
        </div>
      )}
    </div>
  )
}

const HOUR = 3_600_000

/** Ticks on round times in the hub's time zone (whole hours, local midnight), not UTC multiples. */
export function timeTicks(t0: number, t1: number, count: number): number[] {
  const span = t1 - t0
  const steps = [5, 10, 15, 30, 60, 120, 180, 360, 720, 1440, 2880].map((m) => m * 60_000)
  const step = steps.find((s) => span / s <= count) ?? steps[steps.length - 1]
  const offset = zoneOffsetMs(t0)
  const ticks: number[] = []
  for (let t = Math.ceil((t0 + offset) / step) * step - offset; t <= t1; t += step) ticks.push(t)
  return ticks
}

const isMidnight = (t: number) => {
  const p = zonedParts(t)
  return p.hour === 0 && p.minute === 0
}

/** Times for short ranges; a day ("Thu 18") at midnight once the range spans a day; dates only beyond ~1.5 days. */
export function tickLabel(t: number, span: number): string {
  if (span > 36 * HOUR) return formatWeekdayDay(t)
  if (span > 12 * HOUR && isMidnight(t)) return formatWeekdayDay(t)
  return formatTime(t)
}

function tooltipTime(t: number, span: number): string {
  return span > 12 * HOUR ? formatDateTime(t) : formatTime(t)
}
