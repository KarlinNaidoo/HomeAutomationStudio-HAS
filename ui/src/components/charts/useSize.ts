import { useLayoutEffect, useRef, useState } from 'react'
import { formatDecimal } from '../../lib/format'

/** Tracks an element's width so SVG charts render crisp at any size. */
export function useWidth<T extends HTMLElement>(fallback = 600) {
  const ref = useRef<T>(null)
  const [width, setWidth] = useState(fallback)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    const measure = () => setWidth(el.clientWidth || fallback)
    measure()
    if (typeof ResizeObserver === 'undefined') return
    const ro = new ResizeObserver(measure)
    ro.observe(el)
    return () => ro.disconnect()
  }, [fallback])
  return [ref, width] as const
}

/** "Nice" axis ticks: 0 / 5 / 10..., never 3.7 / 7.4. */
export function niceTicks(min: number, max: number, count = 4): number[] {
  if (!Number.isFinite(min) || !Number.isFinite(max)) return [0]
  if (min === max) {
    const pad = Math.abs(min) * 0.1 || 1
    min -= pad
    max += pad
  }
  const span = max - min
  const raw = span / count
  const mag = 10 ** Math.floor(Math.log10(raw))
  const step = [1, 2, 2.5, 5, 10].map((m) => m * mag).find((s) => span / s <= count) ?? 10 * mag
  const start = Math.floor(min / step) * step
  const ticks: number[] = []
  for (let v = start; v <= max + step * 0.5; v += step) ticks.push(Math.round(v * 1e6) / 1e6)
  return ticks
}

export function formatTick(v: number): string {
  if (Math.abs(v) >= 10000) return `${Math.round(v / 1000)}K`
  if (Math.abs(v) >= 1000) return formatDecimal(Math.round(v), 0)
  if (Number.isInteger(v)) return formatDecimal(v, 0)
  // Enough decimals to tell small ticks apart (0.002, 0.004 ...), trailing zeros trimmed.
  const digits = Math.min(4, Math.max(1, -Math.floor(Math.log10(Math.abs(v))) + 1))
  return formatDecimal(v, digits)
}
