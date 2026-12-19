import { useEffect, useState, type ReactNode } from 'react'
import { useNarrow } from '../lib/useNarrow'
import { api } from '../lib/api'
import { passwordIsSet, type WorldView } from '../lib/types'
import type { NetworkUpdate } from '../lib/api'
import { ConfirmDialog } from './ConfirmDialog'

export function NetworkPanel({ world, run, onSelectDevice }: { world: WorldView; run: (p: Promise<unknown>) => void; onSelectDevice: (id: string) => void }) {
  const net = world.network
  const [ssid, setSsid] = useState(net.ssid)
  // The server never sends the password back: the field starts empty and is only sent when typed.
  const [password, setPassword] = useState('')
  const [askReset, setAskReset] = useState(false)
  useEffect(() => { setSsid(net.ssid) }, [net.ssid])
  const hasPassword = passwordIsSet(net.password, net.hasPassword)

  const put = (patch: Partial<NetworkUpdate>) => {
    const { password: _pw, hasPassword: _has, ...rest } = net
    void _pw; void _has
    return run(api.network({ ...rest, ...patch }))
  }
  const credsChanged = ssid !== net.ssid || password !== ''
  const deviceByName = (name?: string | null) => world.devices.find((d) => d.config.name === name)
  const narrow = useNarrow()

  return (
    <div className="stack">
      <Section narrow={narrow} ownHeading title={<>Wi-Fi router <span className={`count ${net.routerOn ? '' : 'off'}`}>{net.routerOn ? 'on' : 'off'}</span></>}>
        <div className="panel-head">
          {!narrow && <h3>Wi-Fi router</h3>}
          <Toggle label="Router power" on={net.routerOn} onChange={(v) => put({ routerOn: v })} />
        </div>
        <div className={`router ${net.routerOn ? 'on' : 'off'}`}>
          <div className="router-waves" aria-hidden><span /><span /><span /></div>
          <div>
            <strong>{net.routerOn ? net.ssid : 'Router off'}</strong>
            <span className="muted small">{net.subnet}.0/24 · WPA2 · channel 6</span>
          </div>
        </div>
        <label className="field">
          <span>Network name (SSID)</span>
          <input value={ssid} onChange={(e) => setSsid(e.target.value)} />
        </label>
        <label className="field">
          <span>Password</span>
          <input type="password" autoComplete="new-password" value={password} placeholder={hasPassword ? 'unchanged' : 'no password'} onChange={(e) => setPassword(e.target.value)} />
        </label>
        {credsChanged && (
          <div className="hint warn">
            Devices keep the old credentials and will fail to join, just like real ones.
            <button className="btn small" onClick={() => { put(password ? { ssid, password } : { ssid }); setPassword('') }}>Apply</button>
          </div>
        )}
      </Section>

      <div className="panel glass">
        <h3>Faults</h3>
        <Toggle label="Hub broker reachable" hint={world.broker} on={net.brokerReachable} onChange={(v) => put({ brokerReachable: v })} />
        <Toggle label="Flaky signal" hint="Random drop-outs and RSSI swings" on={net.flaky} onChange={(v) => put({ flaky: v })} />
        <label className="field">
          <span>Interference: {net.interferenceDb} dB <span className="muted small">(microwave, neighbours on channel 6)</span></span>
          <input type="range" min={0} max={30} value={net.interferenceDb} onChange={(e) => put({ interferenceDb: +e.target.value })} />
        </label>
      </div>

      <Section narrow={narrow} title={<>DHCP leases <span className="count">{world.leases.length}</span></>}>
        <ul className="table-list">
          {world.leases.map((l) => {
            const d = deviceByName(l.device)
            return (
              <li key={l.mac} onClick={() => d && onSelectDevice(d.id)} className={d ? 'clickable' : ''}>
                <span className="mono">{l.ip}</span>
                <span className="ellipsis">{l.device ?? 'removed device'}</span>
              </li>
            )
          })}
        </ul>
      </Section>

      <Section narrow={narrow} title={<>mDNS <span className="count">{world.mdns.length}</span></>}>
        <p className="muted small">What a hub browsing <span className="mono">_esphomelib._tcp</span> would see. Tasmota release builds don&apos;t announce.</p>
        <ul className="table-list">
          {world.mdns.map((m) => (
            <li key={m.deviceId} className="clickable" onClick={() => onSelectDevice(m.deviceId)}>
              <span className="mono ellipsis">{m.host}</span>
              <span className="muted small ellipsis">{m.services[0]}</span>
            </li>
          ))}
        </ul>
      </Section>

      <div className="panel glass">
        <div className="panel-head">
          <h3>People</h3>
          <div className="stepper">
            <button className="btn small" onClick={() => run(api.sim({ people: Math.max(0, world.people - 1) }))}>−</button>
            <span>{world.people}</span>
            <button className="btn small" onClick={() => run(api.sim({ people: Math.min(8, world.people + 1) }))}>＋</button>
          </div>
        </div>
        {world.away.length > 0 && <p className="muted small">Out: {world.away.join(', ')}</p>}
        <ul className="events">
          {world.events.map((e, i) => <li key={i}>{e}</li>)}
        </ul>
        <button className="btn ghost small" onClick={() => setAskReset(true)}>Reset house</button>
        {askReset && (
          <ConfirmDialog title="Reset the house?" confirmLabel="Reset house" danger
            onCancel={() => setAskReset(false)} onConfirm={() => { setAskReset(false); run(api.reset()) }}>
            <p className="muted">The house goes back to the starter setup. Your devices and rooms will be replaced.</p>
          </ConfirmDialog>
        )}
      </div>
    </div>
  )
}

/** A panel; on narrow screens it collapses into an expandable section so the house comes first. */
function Section({ narrow, title, ownHeading, children }: { narrow: boolean; title: ReactNode; ownHeading?: boolean; children: ReactNode }) {
  // Wide: ownHeading panels (the router) draw their heading themselves, next to a control.
  if (!narrow) return <div className="panel glass">{!ownHeading && <h3>{title}</h3>}{children}</div>
  return (
    <details className="panel glass collapsible">
      <summary><h3>{title}</h3></summary>
      {children}
    </details>
  )
}

export function Toggle({ label, hint, on, onChange }: { label: string; hint?: string; on: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="toggle">
      <span>
        {label}
        {hint && <span className="muted small block">{hint}</span>}
      </span>
      <button role="switch" aria-checked={on} aria-label={label} className={`switch ${on ? 'on' : ''}`} onClick={() => onChange(!on)}>
        <span />
      </button>
    </label>
  )
}
