import { useEffect, useMemo, useRef, useState } from 'react'
import { api } from '../lib/api'
import { passwordIsSet, readablePassword, type Catalog, type CircuitPlan, type DeviceView, type WorldView } from '../lib/types'
import { CircuitPanel, DESIGN_TABS, type DesignTab } from './CircuitPanel'
import { SupplyPicker } from './SupplyPicker'
import { ConfirmDialog } from './ConfirmDialog'
import { STAGE_LABEL, ago, fmtAmps, fmtValue, readingName, signalBars, stageTone, withMm2 } from '../lib/format'
import { Pipeline } from './Pipeline'
import { SerialMonitor } from './SerialMonitor'
import { LineChart, pushHistory } from './LineChart'

type Tab = 'live' | 'serial' | 'wiring' | 'design' | 'firmware'

export function DeviceInspector({ device: d, world, catalog, serial, version, run, onEdit, onClose, onExpand }: {
  device: DeviceView
  catalog: Catalog | null
  onExpand?: () => void
  world: WorldView
  serial: string[]
  version: number
  run: (p: Promise<unknown>) => void
  onEdit: () => void
  onClose: () => void
}) {
  const [tab, setTab] = useState<Tab>('live')
  const [ask, setAsk] = useState<'remove' | 'reset' | null>(null)
  const tone = stageTone(d.stage)
  const geyser = world.geysers[d.id]
  const reeds = d.config.parts.filter((p) => p.part === 'reed')
  const hasButton = d.config.board.startsWith('sonoff') || d.config.parts.some((p) => p.part === 'button')
  const act = (action: string, args?: Record<string, string>) => run(api.act(d.id, action, args))

  return (
    <div className="panel glass inspector">
      <div className="inspector-head">
        <div>
          <div className="eyebrow">{d.boardName} · {firmwareName(d.config.firmware)}</div>
          <h2>{d.config.name}</h2>
          <div className="meta">
            <span className={`pill tone-${tone}`}>{STAGE_LABEL[d.stage]}</span>
            {d.ip && <span className="mono small">{d.ip}</span>}
            <span className="mono small muted">{d.config.mac.match(/.{2}/g)?.join(':')}</span>
            <Bars rssi={d.rssi} />
          </div>
          {d.stageDetail && d.stage !== 'Online' && <p className={`hint ${tone === 'bad' ? 'bad' : ''}`}>{d.stageDetail}</p>}
        </div>
        <button className="btn icon ghost" onClick={onClose} aria-label="Close">✕</button>
      </div>

      <div className="actions">
        <button className={`btn ${d.config.powered ? '' : 'primary'}`} onClick={() => act(d.config.powered ? 'power-off' : 'power-on')}>
          {d.config.powered ? '⏻ Unplug' : '⏻ Plug in'}
        </button>
        <button className="btn" onClick={() => act('reboot')} disabled={!d.config.powered}>↻ Reset</button>
        {hasButton && d.stage === 'Online' && <button className="btn" onClick={() => act('button')}>◉ Press button</button>}
        {d.config.board === 'sonoff-dual' && d.stage === 'Online' && <button className="btn" onClick={() => act('button', { index: '2' })}>◉ Button 2</button>}
        {reeds.map((p) => (
          <button key={p.id} className="btn" onClick={() => act('contact', { part: p.id })}>
            {d.contacts[p.id] ? `🚪 Close ${p.name}` : `🚪 Open ${p.name}`}
          </button>
        ))}
        {geyser && <button className="btn" onClick={() => act('shower')}>🚿 Run a shower</button>}
        {!d.config.board.startsWith('sonoff') && <button className="btn" onClick={onEdit}>✎ Rewire</button>}
        <button className="btn ghost" onClick={() => setAsk('reset')}>Factory reset</button>
        <button className="btn ghost danger" onClick={() => setAsk('remove')}>Remove</button>
      </div>
      {ask === 'reset' && (
        <ConfirmDialog title={`Factory reset ${d.config.name}?`} confirmLabel="Factory reset" danger
          onCancel={() => setAsk(null)} onConfirm={() => { setAsk(null); act('factory-reset') }}>
          <p className="muted">This wipes its Wi-Fi credentials and removes it from the hub. You&apos;ll need to onboard it again.</p>
        </ConfirmDialog>
      )}
      {ask === 'remove' && (
        <ConfirmDialog title={`Remove ${d.config.name}?`} confirmLabel="Remove device" danger
          onCancel={() => setAsk(null)} onConfirm={() => { setAsk(null); run(api.removeDevice(d.id)); onClose() }}>
          <p className="muted">The device is unplugged and taken out of the house. The hub removes it too, and doesn&apos;t keep its history.</p>
        </ConfirmDialog>
      )}

      {d.stage === 'Provisioning' && <Provision device={d} world={world} run={run} />}

      {geyser && (
        <div className="geyser">
          <div className="tank" style={{ ['--fill' as string]: `${Math.min(100, Math.max(0, (geyser.waterTemp - 15) / 55 * 100))}%` }}>
            <span>{geyser.waterTemp.toFixed(1)} °C</span>
          </div>
          <div>
            <strong>Geyser {geyser.heating ? 'heating · 3 kW' : geyser.relayOn ? 'at temperature (thermostat open)' : 'switched off'}</strong>
            <p className="muted small">150 L cylinder, thermostat {geyser.setpoint} °C. Turn the relay on from the hub and watch the POW report 3 kW until the thermostat opens.</p>
          </div>
        </div>
      )}

      <Pipeline device={d} hubReachable={world.hub.hubReachable} />

      <div className="tabs" role="tablist">
        {(['live', 'serial', 'wiring', 'design', 'firmware'] as Tab[]).filter((t) => t !== 'design' || !d.config.board.startsWith('sonoff')).map((t) => (
          <button key={t} role="tab" aria-selected={tab === t} className={`tab ${tab === t ? 'on' : ''}`}
            onClick={(e) => { setTab(t); e.currentTarget.scrollIntoView?.({ block: 'nearest', inline: 'nearest' }) }}>
            {t === 'live' ? 'Live data' : t === 'serial' ? 'Serial' : t === 'wiring' ? 'Wiring & power' : t === 'design' ? 'Schematic & 3D' : 'Firmware'}
          </button>
        ))}
      </div>

      {tab === 'live' && <LiveData d={d} catalog={catalog} />}
      {tab === 'serial' && <SerialMonitor deviceId={d.id} live={serial} version={version} />}
      {tab === 'wiring' && <Wiring d={d} world={world} catalog={catalog} run={run} />}
      {tab === 'design' && catalog && <Design d={d} catalog={catalog} onExpand={onExpand} />}
      {tab === 'firmware' && <Firmware d={d} />}
    </div>
  )
}

function firmwareName(f: string) {
  return f === 'esphome' ? 'ESPHome' : f === 'tasmota' ? 'Tasmota 14.4' : 'HAS Pi agent'
}

function Bars({ rssi }: { rssi: number }) {
  const n = signalBars(rssi)
  return (
    <span className="bars" title={`${rssi} dBm`}>
      {[1, 2, 3, 4].map((i) => <span key={i} className={i <= n ? 'on' : ''} style={{ height: 3 + i * 3 }} />)}
      <span className="small mono">{rssi} dBm</span>
    </span>
  )
}

function Provision({ device: d, world, run }: { device: DeviceView; world: WorldView; run: (p: Promise<unknown>) => void }) {
  const [ssid, setSsid] = useState(world.network.ssid)
  const [password, setPassword] = useState('')
  const via = d.config.firmware === 'esphome'
    ? (world.devices.find((x) => x.id === d.id)?.config.board === 'esp8266-d1mini' ? 'Improv Serial (web.esphome.io over USB)' : 'Improv over Bluetooth')
    : d.config.firmware === 'tasmota' ? 'the Tasmota hotspot web page' : 'Raspberry Pi Imager'
  return (
    <div className="provision">
      <strong>This board has no Wi-Fi credentials yet</strong>
      <p className="muted small">Give it your network through {via}. Type the password yourself, so you can see what a wrong one does.</p>
      <div className="row">
        <input aria-label="Wi-Fi network" value={ssid} onChange={(e) => setSsid(e.target.value)} />
        <input aria-label="Wi-Fi password" placeholder="password" value={password} onChange={(e) => setPassword(e.target.value)} />
        <button className="btn primary" onClick={() => run(api.act(d.id, 'provision', { ssid, password }))}>Send</button>
      </div>
    </div>
  )
}

function LiveData({ d, catalog }: { d: DeviceView; catalog: Catalog | null }) {
  const nameOf = (k: string) => readingName(k, d.config.parts, catalog?.parts)
  const hist = useRef(new Map<string, number[]>())
  const last = useRef<Record<string, unknown>>({})
  const [chartKey, setChartKey] = useState<string | null>(null)

  // Record each new numeric reading as a point (browser-side, real time).
  for (const [k, v] of Object.entries(d.readings)) {
    if (typeof v === 'number' && last.current[k] !== v) pushHistory(hist.current, k, v)
    last.current[k] = v
  }
  const numeric = Object.keys(d.readings).filter((k) => typeof d.readings[k] === 'number')
  const key = chartKey && numeric.includes(chartKey) ? chartKey : numeric.find((k) => !k.includes('wifi') && !k.includes('uptime')) ?? numeric[0]
  const state = d.hub?.state ?? {}
  const hubValue = (k: string) => {
    for (const suffix of ['measurement', 'binary_state', 'on_off']) {
      const v = state[`${k}:${suffix}`]
      if (v !== undefined) return v
    }
    if (k.startsWith('relay') && state['relay:on_off'] !== undefined && k === 'relay1') return state['relay:on_off']
    return undefined
  }
  const rows = Object.entries(d.readings)
  const stale = readingsStale(d)
  if (rows.length === 0) return <p className="muted small pad">No readings yet. The device publishes once it is online.</p>
  return (
    <div className="live">
      {key && hist.current.get(key) && (
        <LineChart values={hist.current.get(key)!} unit={nameOf(key).unit ?? ''} label={nameOf(key).name} stepMinutes={5 / 60} sim={false} decimals={2} />
      )}
      {stale && (
        <p className="hint warn small" role="status">
          {d.stage === 'Off' ? 'Unplugged' : STAGE_LABEL[d.stage]}: these are the last values it sent{d.readingsAt ? ` ${ago(d.readingsAt)} ago` : ''}, not live readings.
        </p>
      )}
      <table className={`readings ${stale ? 'stale' : ''}`}>
        <thead><tr><th>Entity</th><th>{stale ? 'Last sent' : 'Device sent'}</th><th>Hub has</th></tr></thead>
        <tbody>
          {rows.map(([k, v]) => {
            const hv = hubValue(k)
            const match = hv !== undefined && fmtValue(hv) === fmtValue(v)
            return (
              <tr key={k} className={typeof v === 'number' ? `clickable ${key === k ? 'sel' : ''}` : ''} onClick={() => typeof v === 'number' && setChartKey(k)}>
                <td className="small" title={k}>{nameOf(k).name}</td>
                <td className={`mono ${stale ? 'muted' : ''}`} title={stale ? 'Stale: the device is not online' : undefined}>{stale && d.stage === 'Off' ? '—' : fmtValue(v)}</td>
                <td className={`mono ${hv === undefined ? 'muted' : match ? 'ok-text' : ''}`}>{hv === undefined ? '—' : fmtValue(hv)}</td>
              </tr>
            )
          })}
        </tbody>
      </table>
      <p className="muted small">Readings include each part&apos;s datasheet accuracy, resolution, lag and noise. {d.onlineSince && `Online for ${ago(d.onlineSince)}.`}</p>
    </div>
  )
}

/** Whether the readings are old: the server's marker when it sends one, else "not online". */
export function readingsStale(d: DeviceView) {
  return d.readingsStale ?? d.stage !== 'Online'
}

/** The device's power plan, schematic, 3D build and parts list, refreshed when it is rewired. */
export function Design({ d, catalog, onExpand, initial = 'power' }: { d: DeviceView; catalog: Catalog; onExpand?: () => void; initial?: DesignTab }) {
  const [tab, setTab] = useState<DesignTab>(initial)
  const [plan, setPlan] = useState<CircuitPlan | null>(null)
  const key = JSON.stringify([d.config.parts, d.config.board, d.config.supplyKind, d.config.supplyVolts, d.config.supplyMa])
  useEffect(() => {
    api.circuit(d.id).then((r) => setPlan(r.plan)).catch(() => setPlan(null))
  }, [d.id, key])
  const board = catalog.boards.find((b) => b.id === d.config.board)
  if (!plan || !board) return <p className="muted small pad">Loading the design…</p>
  return (
    <div className="design">
      <div className="row">
        <div className="tabs small" role="tablist">
          {DESIGN_TABS.map(([t, l]) => <button key={t} role="tab" aria-selected={tab === t} className={`tab ${tab === t ? 'on' : ''}`} onClick={() => setTab(t)}>{l}</button>)}
        </div>
        {onExpand && <button className="btn small ghost" onClick={onExpand}>⤢ Full screen</button>}
      </div>
      <CircuitPanel plan={plan} config={d.config} board={board} catalog={catalog} device={d} tab={tab} />
    </div>
  )
}

function Wiring({ d, world, catalog, run }: { d: DeviceView; world: WorldView; catalog: Catalog | null; run: (p: Promise<unknown>) => void }) {
  const [ssid, setSsid] = useState(d.config.wifiSsid ?? '')
  // Stored password is redacted by the server: start empty, send only when typed.
  const [password, setPassword] = useState('')
  const stored = passwordIsSet(d.config.wifiPassword, d.config.hasWifiPassword)
  const routerPw = readablePassword(world.network.password)
  const mismatch = ssid !== world.network.ssid
    || (password !== '' && routerPw !== null && password !== routerPw)
    || (password === '' && ssid === (d.config.wifiSsid ?? '') && d.config.wifiMatchesRouter === false)
  const pct = Math.min(100, (d.power.peakMa / d.power.supplyMa) * 100)
  const now = Math.min(100, (d.currentMa / d.power.supplyMa) * 100)
  return (
    <div className="wiring">
      <table className="readings">
        <thead><tr><th>Part</th><th>Wiring</th></tr></thead>
        <tbody>
          {d.config.parts.map((p) => (
            <tr key={p.id}>
              <td><strong>{p.name}</strong><span className="muted small block">{p.part}{p.drives ? ` → ${p.drives}` : ''}</span></td>
              <td className="mono small">{Object.entries(p.pins).map(([r, pin]) => `${r}→${pin}`).join('  ') || (d.config.board.startsWith('sonoff') ? 'built in' : 'internal')}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <Issues issues={d.issues} />
      <div className="power">
        <div className="power-bar" role="meter" aria-valuenow={d.currentMa} aria-valuemax={d.power.supplyMa} aria-label="Current draw">
          <span className="peak" style={{ width: `${pct}%` }} />
          <span className="now" style={{ width: `${now}%` }} />
        </div>
        <p className="small">{d.power.summary} Drawing {fmtAmps(d.currentMa / 1000)} now.</p>
        {catalog && !d.config.board.startsWith('sonoff') && (
          <SupplyPicker options={catalog.supplies} value={d.config} onChange={(s) => run(api.updateDevice(d.id, s))} />
        )}
      </div>
      <div className="creds">
        <strong className="small">Wi-Fi stored on the device</strong>
        <div className="row">
          <input aria-label="Stored SSID" value={ssid} onChange={(e) => setSsid(e.target.value)} />
          <input aria-label="Stored password" type="password" autoComplete="new-password" value={password} placeholder={stored ? 'unchanged' : 'no password'} onChange={(e) => setPassword(e.target.value)} />
          <button className="btn small" onClick={() => { run(api.updateDevice(d.id, password ? { wifiSsid: ssid, wifiPassword: password } : { wifiSsid: ssid })); setPassword('') }}>Save & reboot</button>
        </div>
        {mismatch && <p className="hint warn small">These don&apos;t match the router, so the device won&apos;t be able to join.</p>}
      </div>
    </div>
  )
}

export function Issues({ issues }: { issues: { level: string; message: string }[] }) {
  if (issues.length === 0) return <p className="hint ok small">✓ Wiring checks passed.</p>
  return (
    <ul className="issues">
      {issues.map((i, n) => (
        <li key={n} className={i.level}><span className="issue-tag">{i.level}</span>{withMm2(i.message)}</li>
      ))}
    </ul>
  )
}

function Firmware({ d }: { d: DeviceView }) {
  const [text, setText] = useState<string>('')
  const [copied, setCopied] = useState(false)
  const configKey = useMemo(() => JSON.stringify([d.config.parts, d.config.name, d.config.firmware]), [d.config.parts, d.config.name, d.config.firmware])
  useEffect(() => {
    fetch(`/api/devices/${d.id}/firmware`).then((r) => r.text()).then(setText).catch(() => setText('# could not load'))
  }, [d.id, configKey])
  const file = d.config.firmware === 'esphome' ? `${d.nodeName}.yaml` : d.config.firmware === 'tasmota' ? `${d.nodeName}-console.txt` : 'config.yaml'
  return (
    <div className="firmware">
      <div className="row">
        <span className="mono small">{file}</span>
        <button className="btn small" onClick={() => { navigator.clipboard?.writeText(text); setCopied(true); setTimeout(() => setCopied(false), 1500) }}>{copied ? 'Copied' : 'Copy'}</button>
        <a className="btn small" download={file} href={`data:text/plain;charset=utf-8,${encodeURIComponent(text)}`}>Download</a>
      </div>
      <pre className="code">{text}</pre>
    </div>
  )
}
