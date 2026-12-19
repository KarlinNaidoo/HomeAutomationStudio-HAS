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
  // The automation list (also names for the activity feed: "Automation “Hallway light” ran", not its id).
  // Loaded once per page load, then again only when the hub says automations changed.
  const knownAutomations = useRef<Set<string>>(new Set())
  const loadedAutomations = useRef(false)
  // Older hubs don't announce automation changes; until we see the event, config changes refresh them too.
  const hubAnnouncesAutomations = useRef(false)
  const lastAnnounced = useRef(0)
  const refreshAutomations = useCallback(() => {
    loadedAutomations.current = true
    api
      .automations()
      .then((rules) => {
        knownAutomations.current = new Set(rules.map((r) => r.id))
        dispatch({ type: 'automations', rules })
      })
      .catch(() => {
        loadedAutomations.current = false
      })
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
        if (!loadedAutomations.current) refreshAutomations()
      }
      socket.onmessage = (msg) => {
        try {
          const evt = JSON.parse(msg.data) as HomeEvent
          if (evt.type === 'home_config_changed') {
            refreshConfig()
            if (!hubAnnouncesAutomations.current) refreshAutomations()
          } else if (evt.type === 'automations_changed') {
            hubAnnouncesAutomations.current = true
            lastAnnounced.current = Date.now()
            refreshAutomations()
          } else {
            // The reducer records the run time; an unknown id means a rule we haven't loaded yet.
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

  /**
   * After the app saved or deleted an automation: the hub announces the change over the socket, so only
   * fetch ourselves if that announcement doesn't arrive shortly (older hubs, a dropped frame).
   */
  const automationsChanged = useCallback(() => {
    if (!hubAnnouncesAutomations.current) return refreshAutomations()
    const since = Date.now()
    setTimeout(() => {
      if (lastAnnounced.current < since) refreshAutomations()
    }, 1500)
  }, [refreshAutomations])

  return { home, status, command, refreshConfig, refreshAutomations, automationsChanged, removeDevice }
}

function defaultWsUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${proto}://${window.location.host}/ws`
}
