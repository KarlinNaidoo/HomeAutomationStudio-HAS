import { useEffect, useRef, useState } from 'react'
import { api } from './api'
import type { MqttTrafficEntry } from './types'

const KEEP = 400

/** Live tail of the hub's MQTT traffic (polls the gateway's ring buffer for new messages). */
export function useMqttTraffic(paused: boolean, intervalMs = 1500) {
  const [messages, setMessages] = useState<MqttTrafficEntry[]>([])
  const [error, setError] = useState<string>()
  const after = useRef(0)

  useEffect(() => {
    if (paused) return
    let cancelled = false
    const load = () =>
      api
        .mqttTraffic(after.current)
        .then((r) => {
          if (cancelled || r.messages.length === 0) return
          after.current = r.messages[r.messages.length - 1].seq
          setMessages((m) => [...m, ...r.messages].slice(-KEEP))
          setError(undefined)
        })
        .catch((e) => !cancelled && setError(e.message))
    load()
    const t = setInterval(load, intervalMs)
    return () => {
      cancelled = true
      clearInterval(t)
    }
  }, [paused, intervalMs])

  return { messages, error, clear: () => setMessages([]) }
}
