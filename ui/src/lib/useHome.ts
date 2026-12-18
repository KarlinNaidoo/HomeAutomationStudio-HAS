import { useEffect, useReducer, useState } from 'react'
import { emptyHome, homeReducer } from './homeState'
import type { HomeEvent } from './types'

export type LinkStatus = 'connecting' | 'live' | 'reconnecting'

/** Keeps a live mirror of the hub over WebSocket, reconnecting with back-off. */
export function useHome(url = defaultWsUrl()) {
  const [home, dispatch] = useReducer(homeReducer, emptyHome)
  const [status, setStatus] = useState<LinkStatus>('connecting')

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
      }
      socket.onmessage = (msg) => {
        try {
          dispatch(JSON.parse(msg.data) as HomeEvent)
        } catch {
          /* ignore malformed frames */
        }
      }
      socket.onclose = () => {
        if (closed) return
        setStatus('reconnecting')
        const delay = Math.min(250 * 2 ** retry++, 5000)
        timer = setTimeout(connect, delay)
      }
    }
    connect()
    return () => {
      closed = true
      clearTimeout(timer)
      socket?.close()
    }
  }, [url])

  return { home, status }
}

function defaultWsUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${proto}://${window.location.host}/ws`
}
