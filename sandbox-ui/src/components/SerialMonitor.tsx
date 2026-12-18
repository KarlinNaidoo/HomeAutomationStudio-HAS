import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { api } from '../lib/api'

/** Classifies a serial line (ESPHome, ESP-IDF, Tasmota or Linux journal) for colouring. */
export function lineLevel(line: string): 'error' | 'warn' | 'debug' | 'config' | 'boot' | 'info' {
  if (/\]\[E\]|ERROR|Brownout|reason=WRONG_KEY|failed with AP|rc -2/.test(line)) return 'error'
  if (/\]\[W\]|WARNING|Disconnected|failed|CTRL-EVENT-(DISCONNECTED|NETWORK-NOT-FOUND)/i.test(line)) return 'warn'
  if (/\]\[D\]|DEBUG/.test(line)) return 'debug'
  if (/\]\[C\]/.test(line)) return 'config'
  if (/^(ESP-ROM|rst:|mode:|entry|I \(\d+\) boot|load |\s?ets |\[\s+\d+\.\d+\])/.test(line)) return 'boot'
  return 'info'
}

export function SerialMonitor({ deviceId, live, version }: { deviceId: string; live: string[]; version: number }) {
  const [base, setBase] = useState<string[] | null>(null)
  const [mark, setMark] = useState(0)
  const [filter, setFilter] = useState('')
  const [follow, setFollow] = useState(true)
  const box = useRef<HTMLPreElement>(null)

  // Full history comes from the API; lines arriving after that come from the live feed.
  useEffect(() => {
    let cancelled = false
    const liveLen = live.length
    api.serial(deviceId).then((lines) => { if (!cancelled) { setBase(lines); setMark(liveLen) } }).catch(() => setBase([]))
    return () => { cancelled = true }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [deviceId])

  const lines = (base ?? []).concat(live.slice(Math.min(mark, live.length)))
  const shown = filter ? lines.filter((l) => l.toLowerCase().includes(filter.toLowerCase())) : lines

  useLayoutEffect(() => {
    if (follow && box.current) box.current.scrollTop = box.current.scrollHeight
  }, [version, follow, shown.length])

  return (
    <div className="serial">
      <div className="row">
        <input placeholder="Filter (e.g. wifi, mqtt, dht)" value={filter} onChange={(e) => setFilter(e.target.value)} aria-label="Filter serial output" />
        <label className="small check"><input type="checkbox" checked={follow} onChange={(e) => setFollow(e.target.checked)} /> Follow</label>
        <span className="muted small">115200 baud</span>
      </div>
      <pre className="terminal" ref={box} onScroll={(e) => {
        const el = e.currentTarget
        const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 24
        if (atBottom !== follow) setFollow(atBottom)
      }}>
        {base === null ? 'Opening serial port…' : shown.slice(-800).map((l, i) => <span key={i} className={`ln ${lineLevel(l)}`}>{l || ' '}{'\n'}</span>)}
      </pre>
    </div>
  )
}
