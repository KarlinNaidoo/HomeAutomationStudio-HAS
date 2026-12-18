import { useEffect, useMemo, useState } from 'react'
import { api, ApiError } from './api'
import type { Point } from '../components/charts/LineChart'
import type { StateValue } from './types'

export type HistoryStatus = 'loading' | 'ready' | 'unavailable' | 'error'

/**
 * Loads a capability's history from the hub and keeps it live by appending the latest
 * value, so the chart moves as the device reports without polling.
 */
export function useHistory(deviceId: string, capabilityId: string, hours: number, live: StateValue | undefined, raw = false) {
  const [points, setPoints] = useState<Point[]>([])
  const [status, setStatus] = useState<HistoryStatus>('loading')

  useEffect(() => {
    let cancelled = false
    setStatus('loading')
    // ~150 buckets per view keeps charts fast at any range.
    const bucket = raw ? undefined : Math.max(10, Math.round((hours * 3600) / 150))
    api
      .history(deviceId, capabilityId, hours, bucket)
      .then((r) => {
        if (cancelled) return
        setPoints(
          r.points
            .filter((p) => typeof p.value === 'number')
            .map((p) => ({ t: new Date(p.time).getTime(), v: p.value as number })),
        )
        setStatus('ready')
      })
      .catch((e) => {
        if (cancelled) return
        setPoints([])
        setStatus(e instanceof ApiError && (e.status === 503 || e.status === 502) ? 'unavailable' : 'error')
      })
    return () => {
      cancelled = true
    }
  }, [deviceId, capabilityId, hours, raw])

  const liveNum = typeof live === 'boolean' ? (live ? 1 : 0) : typeof live === 'number' ? live : undefined
  const withLive = useMemo(() => {
    if (liveNum === undefined) return points
    const now = Date.now()
    const last = points[points.length - 1]
    if (last && last.v === liveNum && now - last.t < 60_000) return points
    return [...points, { t: now, v: liveNum }]
  }, [points, liveNum])

  return { points: withLive, status }
}
