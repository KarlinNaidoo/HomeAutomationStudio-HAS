import { Fragment, useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { componentLabel, deviceIcon, formatUptime, formatValue, isDiagnostic, protocolLabel, uptimeSeconds, wifiSignal } from '../lib/devices'
import { timeAgo } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, effectiveValue, groupByComponent, isPending } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { useHistory } from '../lib/useHistory'
import type { Capability, DeviceSnapshot, StateValue } from '../lib/types'
import { LineChart } from './charts/LineChart'
import { DataTable } from './charts/DataTable'
import { ColorPicker, Segmented, Slider, Switch } from './Controls'
import { SignalBars } from './SignalBars'

interface Props {
  home: HomeState
  device: DeviceSnapshot
  onClose: () => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}

export function DeviceDrawer({ home, device, onClose, onCommand }: Props) {
  const id = device.descriptor.id
  const d = device.descriptor
  const meta = home.config.devices[id]
  const name = displayName(home, id)
  const [editing, setEditing] = useState(false)
  const [draftName, setDraftName] = useState(name)

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])

  const groups = groupByComponent(d.capabilities)
  // A component with a single read-only value (e.g. "Energy power") becomes a compact reading tile.
  const isReading = (caps: Capability[]) => caps.length === 1 && (caps[0].kind === 'measurement' || caps[0].kind === 'binary_state')
  const diagnostics = groups.filter(([, caps]) => caps.every(isDiagnostic))
  const readings = groups.filter(([, caps]) => !caps.every(isDiagnostic)).filter(([, caps]) => isReading(caps)).map(([component, caps]) => [component, caps[0]] as const)
  const controlGroups = groups.filter(([, caps]) => !isReading(caps))
  const send = (cap: Capability, v: StateValue) => onCommand(id, cap.id, v)
  const val = (cap: Capability) => effectiveValue(home, id, cap.id)

  const saveName = async () => {
    setEditing(false)
    if (draftName.trim() && draftName.trim() !== name) await api.updateDevice(id, { name: draftName.trim() })
  }

  return (
    <div className="drawer-backdrop" onClick={onClose}>
      <aside className="drawer glass" role="dialog" aria-modal="true" aria-label={`${name} details`} onClick={(e) => e.stopPropagation()}>
        <header className="drawer-head">
          <span className="tile-icon big">
            <Icon name={deviceIcon(device, meta?.icon)} size={26} />
          </span>
          <div className="drawer-title">
            {editing ? (
              <input
                autoFocus
                aria-label="Device name"
                value={draftName}
                onChange={(e) => setDraftName(e.target.value)}
                onBlur={saveName}
                onKeyDown={(e) => e.key === 'Enter' && saveName()}
              />
            ) : (
              <h2>
                {name}
                <button type="button" className="icon-btn" aria-label="Rename device" onClick={() => setEditing(true)}>
                  <Icon name="edit" size={16} />
                </button>
              </h2>
            )}
            <p className="muted">
              <span className={`dot ${device.online ? 'up' : 'down'}`} /> {device.online ? 'Online' : 'Offline'} · {protocolLabel(d.adapterId)}
              {d.model ? ` · ${d.model}` : ''}
            </p>
          </div>
          <button
            type="button"
            className={`icon-btn${meta?.favourite ? ' starred' : ''}`}
            aria-label={meta?.favourite ? 'Remove from favourites' : 'Add to favourites'}
            aria-pressed={!!meta?.favourite}
            onClick={() => api.updateDevice(id, { favourite: !meta?.favourite })}
          >
            <Icon name="star" />
          </button>
          <button type="button" className="icon-btn" aria-label="Close" onClick={onClose}>
            <Icon name="close" />
          </button>
        </header>

        <label className="field inline">
          <span>Room</span>
          <select
            aria-label="Room"
            value={meta?.roomId ?? ''}
            onChange={(e) => api.updateDevice(id, { roomId: e.target.value, adopted: true })}
          >
            <option value="">No room</option>
            {home.config.rooms.map((r) => (
              <option key={r.id} value={r.id}>
                {r.name}
              </option>
            ))}
          </select>
        </label>

        {readings.length > 0 && (
          <section className="drawer-section">
            <h3 className="section-title">Readings</h3>
            <div className="readings">
              {readings.map(([component, c]) => (
                <div key={c.id} className="reading-tile glass-inset">
                  <span className="muted">{componentLabel(home, id, component, d.metadata[`name.${component}`])}</span>
                  <span className="reading">{formatValue(c, val(c))}</span>
                </div>
              ))}
            </div>
          </section>
        )}

        <section className="drawer-section">
          {controlGroups.map(([component, caps]) => {
            const power = caps.find((c) => c.kind === 'on_off')
            const rest = caps.filter((c) => c !== power)
            const readOnly = rest.filter((c) => c.kind === 'measurement' || c.kind === 'binary_state')
            const controls = rest.filter((c) => !readOnly.includes(c))
            return (
              <div key={component} className="component glass-inset">
                <div className="component-head">
                  <strong>{componentLabel(home, id, component, d.metadata[`name.${component}`])}</strong>
                  {power && (
                    <Switch
                      checked={val(power) === true}
                      label={`${componentLabel(home, id, component)} power`}
                      disabled={!device.online || !power.writable}
                      pending={isPending(home, id, power.id)}
                      onChange={(v) => send(power, v)}
                    />
                  )}
                </div>
                {controls.map((c) => (
                  <Control key={c.id} cap={c} value={val(c)} disabled={!device.online} onChange={(v) => send(c, v)} />
                ))}
                {readOnly.map((c) => (
                    <div key={c.id} className="reading-row">
                      <span>{c.deviceClass ? capitalise(c.deviceClass) : 'Value'}</span>
                      <span className="reading">{formatValue(c, val(c))}</span>
                    </div>
                  ))}
              </div>
            )
          })}
        </section>

        <HistorySection home={home} device={device} />

        <section className="drawer-section">
          <h3 className="section-title">Connection &amp; device info</h3>
          <dl className="info">
            <dt>Status</dt>
            <dd>
              <span className={`pill ${device.online ? 'ok' : 'bad'}`}>{device.online ? 'Online' : 'Offline'}</span>
            </dd>
            <dt>Wi-Fi signal</dt>
            <dd>
              <SignalBars dbm={wifiSignal(device)} />
            </dd>
            <dt>Uptime</dt>
            <dd>{uptimeSeconds(device) !== undefined ? formatUptime(uptimeSeconds(device)!) : '–'}</dd>
            {diagnostics
              .flatMap(([, caps]) => caps)
              .filter((c) => c.deviceClass !== 'signal_strength' && c.deviceClass !== 'duration')
              .map((c) => (
                <Fragment key={c.id}>
                  <dt>{componentLabel(home, id, c.component, d.metadata[`name.${c.component}`])}</dt>
                  <dd>{formatValue(c, val(c))}</dd>
                </Fragment>
              ))}
            <dt>Protocol</dt>
            <dd>{protocolLabel(d.adapterId)}{d.metadata.topic ? ` · ${d.metadata.topic}` : ''}</dd>
            <dt>Manufacturer</dt>
            <dd>{d.manufacturer ?? '–'}</dd>
            <dt>Model</dt>
            <dd>{d.model ?? '–'}</dd>
            <dt>Firmware</dt>
            <dd>{d.firmware ?? '–'}</dd>
            {d.metadata.ip && (
              <>
                <dt>IP address</dt>
                <dd>{d.metadata.ip}</dd>
              </>
            )}
            <dt>Last seen</dt>
            <dd>
              {timeAgo(device.lastSeen)} <span className="muted">({new Date(device.lastSeen).toLocaleTimeString()})</span>
            </dd>
            <dt>Device id</dt>
            <dd className="mono">{id}</dd>
          </dl>
        </section>
      </aside>
    </div>
  )
}

function Control({ cap, value, disabled, onChange }: { cap: Capability; value: StateValue | undefined; disabled: boolean; onChange: (v: StateValue) => void }) {
  switch (cap.kind) {
    case 'brightness':
      return <Slider label="Brightness" unit="%" value={typeof value === 'number' ? value : undefined} disabled={disabled || !cap.writable} onCommit={onChange} />
    case 'color_temp':
      return (
        <Slider
          label="White tone"
          className="warmth"
          min={cap.min ?? 153}
          max={cap.max ?? 500}
          value={typeof value === 'number' ? value : undefined}
          disabled={disabled || !cap.writable}
          onCommit={onChange}
        />
      )
    case 'color_rgb':
      return <ColorPicker label="Colour" value={typeof value === 'string' ? value : undefined} disabled={disabled || !cap.writable} onChange={onChange} />
    case 'effect':
      return (
        <label className="field inline">
          <span>Effect</span>
          <select aria-label="Effect" value={typeof value === 'string' ? value : ''} disabled={disabled || !cap.writable} onChange={(e) => onChange(e.target.value)}>
            {(cap.options ?? []).map((o) => (
              <option key={o}>{o}</option>
            ))}
          </select>
        </label>
      )
    default:
      return null
  }
}

const RANGES = [
  { value: '1', label: '1h' },
  { value: '6', label: '6h' },
  { value: '24', label: '24h' },
  { value: '168', label: '7d' },
] as const

function HistorySection({ home, device }: { home: HomeState; device: DeviceSnapshot }) {
  const id = device.descriptor.id
  const chartable = useMemo(
    () =>
      device.descriptor.capabilities.filter(
        (c) => (c.kind === 'measurement' && c.deviceClass !== 'today') || c.kind === 'on_off' || c.kind === 'binary_state',
      ),
    [device.descriptor.capabilities],
  )
  const preferred = chartable.find((c) => c.id === 'energy_power:measurement') ?? chartable.find((c) => c.kind === 'measurement') ?? chartable[0]
  const [capId, setCapId] = useState(preferred?.id)
  const [range, setRange] = useState<(typeof RANGES)[number]['value']>('24')
  const [showTable, setShowTable] = useState(false)
  const cap = chartable.find((c) => c.id === capId) ?? preferred
  const isBool = cap?.kind === 'on_off' || cap?.kind === 'binary_state'
  const { points, status } = useHistory(id, cap?.id ?? '', Number(range), cap ? effectiveValue(home, id, cap.id) : undefined, isBool)

  if (!cap) return null
  const fmt = (v: number) => (isBool ? formatValue(cap, v >= 0.5) : formatValue(cap, v))
  const label = cap.kind === 'measurement' ? capitalise(cap.deviceClass ?? cap.component.replace(/_/g, ' ')) : capitalise(cap.component.replace(/_/g, ' '))

  return (
    <section className="drawer-section">
      <div className="section-head">
        <h3 className="section-title">History</h3>
        <Segmented label="Time range" options={[...RANGES]} value={range} onChange={setRange} />
      </div>
      {chartable.length > 1 && (
        <div className="chips" role="tablist" aria-label="Value to chart">
          {chartable.map((c) => (
            <button key={c.id} type="button" role="tab" aria-selected={c.id === cap.id} className="chip" onClick={() => setCapId(c.id)}>
              {c.kind === 'measurement' ? capitalise(c.deviceClass ?? c.component) : capitalise(c.component.replace(/_/g, ' '))}
            </button>
          ))}
        </div>
      )}
      {status === 'unavailable' ? (
        <p className="chart-empty">History needs the analytics service. It starts with the Docker stack.</p>
      ) : (
        <div className={status === 'loading' ? 'refetching' : ''}>
          <LineChart points={points} label={label} formatValue={fmt} step={isBool} yDomain={isBool ? [0, 1] : undefined} height={190} />
        </div>
      )}
      {points.length > 0 && (
        <button type="button" className="link-btn" onClick={() => setShowTable((s) => !s)} aria-expanded={showTable}>
          {showTable ? 'Hide table' : 'Show as table'}
        </button>
      )}
      {showTable && (
        <DataTable
          valueLabel={label}
          rows={points
            .slice(-50)
            .reverse()
            .map((p) => ({ label: new Date(p.t).toLocaleString(), value: fmt(p.v) }))}
        />
      )}
    </section>
  )
}

function capitalise(s: string) {
  const t = s.replace(/_/g, ' ')
  return t.charAt(0).toUpperCase() + t.slice(1)
}
