import { useCallback, useEffect, useReducer, useRef, useState } from 'react'
import { api } from './api'
import { emptyHome, homeReducer } from './homeState'
import type { HomeEvent, StateValue } from './types'

export type LinkStatus = 'connecting' | 'live' | 'reconnecting'

const PENDING_TIMEOUT_MS = 4000

/** Live mirror of the hub over WebSocket (auto-reconnecting) plus the home configuration. */
export function useHome(url = defaultWsUrl()) {
  const [home, dispatch] = useReducer(homeReducer, emptyHome)
  const [status, setStatus] = useState<LinkStatus>('connecting')

  const refreshConfig = useCallback(() => {
    api.home().then((config) => dispatch({ type: 'config', config })).catch(() => {})
  }, [])
  // Automation names for the activity feed ("Automation “Hallway light” ran", not its id).
  const knownAutomations = useRef<Set<string>>(new Set())
  const refreshAutomations = useCallback(() => {
    api
      .automations()
      .then((rules) => {
        knownAutomations.current = new Set(rules.map((r) => r.id))
        dispatch({ type: 'automation_names', names: Object.fromEntries(rules.map((r) => [r.id, r.name || r.id])) })
      })
      .catch(() => {})
  }, [])

  useEffect(() => {
    let socket: WebSocket | undefined
    let retry = 0
    let timer: ReturnType<typeof setTimeout> | undefined
    let closed = false

    const connect = () => {
      socket = new WebSocket(url)
      socket.onopen = () => {
        retry = 0
        setStatus('live')
        refreshConfig()
        refreshAutomations()
      }
      socket.onmessage = (msg) => {
        try {
          const evt = JSON.parse(msg.data) as HomeEvent
          if (evt.type === 'home_config_changed') {
            refreshConfig()
            refreshAutomations()
          } else {
            if (evt.type === 'automation_triggered' && !knownAutomations.current.has(evt.automationId)) refreshAutomations()
            dispatch(evt)
          }
        } catch {
          /* ignore malformed frames */
        }
      }
      socket.onclose = () => {
        if (closed) return
        setStatus('reconnecting')
        timer = setTimeout(connect, Math.min(250 * 2 ** retry++, 5000))
      }
    }
    connect()
    const expiry = setInterval(() => dispatch({ type: 'expire_pending', now: Date.now(), maxAgeMs: PENDING_TIMEOUT_MS }), 1000)
    return () => {
      closed = true
      clearTimeout(timer)
      clearInterval(expiry)
      socket?.close()
    }
  }, [url, refreshConfig, refreshAutomations])

  /** Sends a command and shows the new value immediately; it reverts if the device never confirms. */
  const command = useCallback((deviceId: string, capabilityId: string, value: StateValue) => {
    dispatch({ type: 'optimistic', deviceId, capabilityId, value, now: Date.now() })
    return api.sendCommand(deviceId, capabilityId, value).catch((e) => {
      dispatch({ type: 'clear_pending', deviceId, capabilityId })
      throw e
    })
  }, [])

  /** Drops a device the hub has forgotten (the hub may also announce it with device_removed). */
  const removeDevice = useCallback((deviceId: string) => {
    dispatch({ type: 'device_removed', deviceId, timestamp: new Date().toISOString() })
  }, [])

  return { home, status, command, refreshConfig, refreshAutomations, removeDevice }
}

function defaultWsUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${proto}://${window.location.host}/ws`
}
