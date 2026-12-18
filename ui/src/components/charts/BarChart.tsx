import { useState } from 'react'
import { formatTick, niceTicks, useWidth } from './useSize'

export interface Bar {
  key: string
  label: string
  value: number
}

interface Props {
  bars: Bar[]
  label: string
  formatValue: (v: number) => string
  height?: number
  /** Key of the bar to direct-label (e.g. today). */
  highlight?: string
  color?: string
}

const PAD = { top: 20, right: 8, bottom: 26, left: 40 }

/** Columns capped at 24px with a 4px rounded data end, square at the baseline. */
export function BarChart({ bars, label, formatValue, height = 200, highlight, color = 'var(--series-1)' }: Props) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const max = Math.max(0, ...bars.map((b) => b.value))
  const ticks = niceTicks(0, max || 1)
  const yMax = ticks[ticks.length - 1]
  const iw = Math.max(10, width - PAD.left - PAD.right)
  const ih = height - PAD.top - PAD.bottom
  const band = iw / Math.max(1, bars.length)
  const bw = Math.min(24, band * 0.6)
  const y = (v: number) => PAD.top + ih - (v / (yMax || 1)) * ih

  return (
    <div ref={ref} className="chart" style={{ height }}>
      <svg width={width} height={height} role="img" aria-label={label}>
        {ticks.map((t) => (
          <g key={t}>
            <line className={t === 0 ? 'baseline' : 'grid'} x1={PAD.left} x2={PAD.left + iw} y1={y(t)} y2={y(t)} />
            <text className="tick" x={PAD.left - 8} y={y(t)} dy="0.32em" textAnchor="end">
              {formatTick(t)}
            </text>
          </g>
        ))}
        {bars.map((b, i) => {
          const cx = PAD.left + band * i + band / 2
          const top = y(b.value)
          const h = Math.max(0, y(0) - top)
          const r = Math.min(4, h)
          const x0 = cx - bw / 2
          const path = h > 0 ? `M${x0},${y(0)}V${top + r}Q${x0},${top} ${x0 + r},${top}H${x0 + bw - r}Q${x0 + bw},${top} ${x0 + bw},${top + r}V${y(0)}Z` : ''
          return (
            <g key={b.key}>
              {path && <path d={path} fill={color} opacity={hover === null || hover === i ? 1 : 0.55} />}
              {b.key === highlight && b.value > 0 && (
                <text className="bar-label" x={cx} y={top - 6} textAnchor="middle">
                  {formatValue(b.value)}
                </text>
              )}
              <text className="tick" x={cx} y={height - 8} textAnchor="middle">
                {b.label}
              </text>
              <rect
                x={cx - band / 2}
                y={PAD.top}
                width={band}
                height={ih}
                fill="transparent"
                tabIndex={0}
                aria-label={`${b.label}: ${formatValue(b.value)}`}
                onPointerEnter={() => setHover(i)}
                onPointerLeave={() => setHover(null)}
                onFocus={() => setHover(i)}
                onBlur={() => setHover(null)}
              />
            </g>
          )
        })}
      </svg>
      {hover !== null && (
        <div className="tooltip" role="status" style={{ left: Math.min(Math.max(PAD.left + band * hover + band / 2, 70), width - 70), top: 0 }}>
          <strong>{formatValue(bars[hover].value)}</strong>
          <span>
            <i className="key" style={{ background: color }} />
            {bars[hover].label}
          </span>
        </div>
      )}
    </div>
  )
}
