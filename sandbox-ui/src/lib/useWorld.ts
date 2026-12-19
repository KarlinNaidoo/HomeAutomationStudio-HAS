import { useEffect, useRef, useState } from 'react'
import type { FeedEntry, MqttPacket, WorldView } from './types'

const SERIAL_CAP = 1500
const PACKET_CAP = 400

export interface Packet extends MqttPacket { deviceId: string; seq: number; simAt?: string | null }

export interface Live {
  world: WorldView | null
  connected: boolean
  serial: Record<string, string[]>
  packets: Packet[]
  /** Increments whenever new feed lines arrive, to re-render consumers cheaply. */
  version: number
}

/** Applies a batch of feed entries to the serial and packet buffers (pure, for tests). */
export function applyFeed(serial: Record<string, string[]>, packets: Packet[], feed: FeedEntry[]) {
  for (const f of feed) {
    if (f.kind === 'serial' && f.line != null) {
      const buf = serial[f.deviceId] ?? (serial[f.deviceId] = [])
      buf.push(f.line)
      if (buf.length > SERIAL_CAP) buf.splice(0, buf.length - SERIAL_CAP)
    } else if (f.kind === 'mqtt' && f.packet) {
      packets.push({ ...f.packet, deviceId: f.deviceId, seq: f.seq, ...(f.simAt ? { simAt: f.simAt } : {}) })
    }
  }
  if (packets.length > PACKET_CAP) packets.splice(0, packets.length - PACKET_CAP)
}

/** Live connection to the sandbox: world snapshots plus serial and MQTT feeds over one WebSocket. */
export function useWorld(): Live {
  const [world, setWorld] = useState<WorldView | null>(null)
  const [connected, setConnected] = useState(false)
  const [version, setVersion] = useState(0)
  const serial = useRef<Record<string, string[]>>({})
  const packets = useRef<Packet[]>([])

  useEffect(() => {
    let ws: WebSocket | null = null
    let closed = false
    let retry: ReturnType<typeof setTimeout> | undefined
    const open = () => {
      const proto = location.protocol === 'https:' ? 'wss' : 'ws'
      ws = new WebSocket(`${proto}://${location.host}/ws`)
      ws.onopen = () => {
        setConnected(true)
        serial.current = {}
        packets.current = []
      }
      ws.onmessage = (ev) => {
        const msg = JSON.parse(ev.data) as { world?: WorldView | null; feed?: FeedEntry[] }
        if (msg.world) setWorld(msg.world)
        if (msg.feed?.length) {
          applyFeed(serial.current, packets.current, msg.feed)
          setVersion((v) => v + 1)
        }
      }
      ws.onclose = () => {
        setConnected(false)
        if (!closed) retry = setTimeout(open, 1500)
      }
    }
    open()
    return () => {
      closed = true
      clearTimeout(retry)
      ws?.close()
    }
  }, [])

  return { world, connected, serial: serial.current, packets: packets.current, version }
}
