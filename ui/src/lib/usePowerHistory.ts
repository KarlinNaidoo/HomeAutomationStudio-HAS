import { useEffect, useState } from 'react'
import { api } from './api'
import type { Point } from '../components/charts/LineChart'

const BUCKET_S = 600

/** Whole-house power over the last 24 h: every meter's history summed per 10-minute bucket. */
export function usePowerHistory(meterIds: string[], livePowerW: number) {
  const [points, setPoints] = useState<Point[]>([])
  const [status, setStatus] = useState<'loading' | 'ready' | 'unavailable'>('loading')
  const key = meterIds.slice().sort().join(',')

  useEffect(() => {
    let cancelled = false
    const ids = key ? key.split(',') : []
    if (ids.length === 0) {
      setPoints([])
      setStatus('ready')
      return
    }
    const load = () =>
      Promise.all(ids.map((id) => api.history(id, 'energy_power:measurement', 24, BUCKET_S).then((r) => r.points)))
        .then((series) => {
          if (cancelled) return
          const sums = new Map<number, number>()
          for (const s of series)
            for (const p of s) {
              if (typeof p.value !== 'number') continue
              const t = Math.floor(new Date(p.time).getTime() / (BUCKET_S * 1000)) * BUCKET_S * 1000
              sums.set(t, (sums.get(t) ?? 0) + p.value)
            }
          setPoints([...sums.entries()].sort(([a], [b]) => a - b).map(([t, v]) => ({ t, v })))
          setStatus('ready')
        })
        .catch(() => !cancelled && (setPoints([]), setStatus('unavailable')))
    load()
    const timer = setInterval(load, 60_000)
    return () => {
      cancelled = true
      clearInterval(timer)
    }
  }, [key])

  const last = points[points.length - 1]
  const withLive = status === 'ready' && points.length > 0 && (!last || Date.now() - last.t > 30_000) ? [...points, { t: Date.now(), v: livePowerW }] : points
  return { points: withLive, status }
}
