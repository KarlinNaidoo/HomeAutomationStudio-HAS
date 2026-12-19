import { Fragment, useEffect, useMemo, useState } from 'react'
import { api, ApiError } from '../lib/api'
import { capabilityNames, classLabel, componentLabel, deviceIcon, formatUptime, formatValue, isDiagnostic, primaryToggle, protocolLabel, readingCapabilities, staleHint, uptimeSeconds, wifiSignal } from '../lib/devices'
import { formatDateTime, formatWhen, timeAgo } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, effectiveValue, groupByComponent, isPending } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { useHistory } from '../lib/useHistory'
import type { Capability, DeviceSnapshot, StateValue } from '../lib/types'
import { LineChart } from './charts/LineChart'
import { DataTable } from './charts/DataTable'
import { ColorPicker, Segmented, Slider, Switch } from './Controls'
import { SignalBars } from './SignalBars'
import { ConfirmButton } from './ConfirmButton'
import { Portal } from './Portal'

interface Props {
  home: HomeState
  device: DeviceSnapshot
  onClose: () => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
  /** Called after the hub forgot the device, so it can be dropped from local state. */
  onForgotten?: (deviceId: string) => void
}

export function DeviceDrawer({ home, device, onClose, onCommand, onForgotten }: Props) {
  const id = device.descriptor.id
  const d = device.descriptor
  const meta = home.config.devices[id]
  const name = displayName(home, id)
  const [editing, setEditing] = useState(false)
  const [draftName, setDraftName] = useState(name)
  const [error, setError] = useState<string>()
  const [usages, setUsages] = useState<{ id: string; name: string }[] | 'loading'>()
  const stale = staleHint(device)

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
  // An offline device's last values may be stale or missing: show them as unknown rather than "0%".
  const val = (cap: Capability) => (device.online ? effectiveValue(home, id, cap.id) : undefined)
  const proto = protocolLabel(d)
  const attempt = (p: Promise<unknown>) => p.then(() => setError(undefined)).catch((e: Error) => setError(e.message))

  const saveName = async () => {
    setEditing(false)
    if (draftName.trim() && draftName.trim() !== name) await attempt(api.updateDevice(id, { name: draftName.trim() }))
  }

  const checkUsages = () => {
    setUsages('loading')
    api
      .deviceUsages(id)
      .then(setUsages)
      .catch(() => setUsages(undefined))
  }
  const usageWarning =
    usages === 'loading' ? (
      'Checking automations…'
    ) : usages && usages.length > 0 ? (
      <>
        Used by {usages.length === 1 ? '1 automation' : `${usages.length} automations`}: {usages.map((u) => u.name || u.id).join(', ')}. They’ll show
        “Missing device” until you edit them.
      </>
    ) : undefined

  const forget = async () => {
    try {
      await api.deleteDevice(id)
    } catch (e) {
      // Already gone on the hub: drop it here too.
      if (!(e instanceof ApiError && e.status === 404)) {
        setError(`Couldn’t forget this device: ${(e as Error).message}`)
        return
      }
    }
    onForgotten?.(id)
    onClose()
  }

  return (
    <Portal>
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
              <span className={`dot ${!device.online ? 'down' : stale ? 'stale' : 'up'}`} /> {!device.online ? 'Offline' : stale ?? 'Online'} · {proto}
              {d.model ? ` · ${d.model}` : ''}
            </p>
          </div>
          <button
            type="button"
            className={`icon-btn${meta?.favourite ? ' starred' : ''}`}
            aria-label={meta?.favourite ? 'Remove from favourites' : 'Add to favourites'}
            aria-pressed={!!meta?.favourite}
            onClick={() => attempt(api.updateDevice(id, { favourite: !meta?.favourite }))}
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
            onChange={(e) => attempt(api.updateDevice(id, { roomId: e.target.value, adopted: true }))}
          >
            <option value="">No room</option>
            {home.config.rooms.map((r) => (
              <option key={r.id} value={r.id}>
                {r.name}
              </option>
            ))}
          </select>
        </label>
        {error && <p className="banner warn" role="alert">{error}</p>}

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
                      label={switchLabel(name, componentLabel(home, id, component, d.metadata[`name.${component}`]))}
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
                      <span>{c.deviceClass ? classLabel(c.deviceClass) : 'Value'}</span>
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
              <span className={`pill ${!device.online ? 'bad' : stale ? 'warn' : 'ok'}`}>{!device.online ? 'Offline' : stale ? 'Quiet' : 'Online'}</span>
              {stale && <span className="muted"> {stale}</span>}
            </dd>
            <dt>Wi-Fi signal</dt>
            <dd>
              <SignalBars dbm={device.online ? wifiSignal(device) : undefined} />
            </dd>
            <dt>Uptime</dt>
            <dd>{device.online && uptimeSeconds(device) !== undefined ? formatUptime(uptimeSeconds(device)!) : '–'}</dd>
            {diagnostics
              .flatMap(([, caps]) => caps)
              .filter((c) => c.deviceClass !== 'signal_strength' && c.deviceClass !== 'duration')
              .map((c) => (
                <Fragment key={c.id}>
                  <dt>{componentLabel(home, id, c.component, d.metadata[`name.${c.component}`])}</dt>
                  <dd>{formatValue(c, val(c))}</dd>
                </Fragment>
              ))}
            <dt>Connects via</dt>
            <dd>{proto}{d.metadata.topic ? ` · ${d.metadata.topic}` : ''}</dd>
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
              {timeAgo(device.lastSeen)} <span className="muted">({formatWhen(device.lastSeen)})</span>
            </dd>
            <dt>Device id</dt>
            <dd className="mono">{id}</dd>
          </dl>
        </section>

        <section className="drawer-section danger-zone">
          <p className="muted">
            {device.online
              ? 'Forgetting removes this device and its settings from the hub. If it is still powered on, it will be found again.'
              : 'Replaced or retired this device? Forget it to remove it from lists and pickers.'}
          </p>
          <div>
            <ConfirmButton
              label={`Forget ${name}`}
              question={`Forget ${name}?`}
              detail={usageWarning}
              onAsk={checkUsages}
              confirmLabel="Forget device"
              className="btn danger-outline"
              onConfirm={forget}
            >
              <Icon name="trash" size={16} /> Forget device
            </ConfirmButton>
          </div>
        </section>
      </aside>
    </div>
    </Portal>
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
  const preferred = useMemo(() => primaryChartCapability(device, chartable), [device, chartable])
  const [capId, setCapId] = useState(preferred?.id)
  const [range, setRange] = useState<(typeof RANGES)[number]['value']>('24')
  const [showTable, setShowTable] = useState(false)
  const cap = chartable.find((c) => c.id === capId) ?? preferred
  const isBool = cap?.kind === 'on_off' || cap?.kind === 'binary_state'
  const { points, status } = useHistory(id, cap?.id ?? '', Number(range), cap ? effectiveValue(home, id, cap.id) : undefined, isBool)
  const names = useMemo(() => capabilityNames(home, device, chartable), [home.config, device, chartable])

  if (!cap) return null
  const fmt = (v: number) => (isBool ? formatValue(cap, v >= 0.5) : formatValue(cap, v))
  const label = names.get(cap.id) ?? cap.component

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
              {names.get(c.id)}
            </button>
          ))}
        </div>
      )}
      {status === 'unavailable' ? (
        <p className="chart-empty">History needs the analytics service. It starts with the Docker stack.</p>
      ) : (
        <div className={status === 'loading' ? 'refetching' : ''}>
          <LineChart
            points={points}
            label={label}
            formatValue={fmt}
            step={isBool}
            yDomain={isBool ? [0, 1] : undefined}
            yTicks={isBool ? [0, 1] : undefined}
            formatYTick={isBool ? (v) => formatValue(cap, v >= 0.5) : undefined}
            height={190}
          />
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
            .map((p) => ({ label: formatDateTime(p.t), value: fmt(p.v) }))}
        />
      )}
    </section>
  )
}

/**
 * What the history chart opens on: a meter's power, a light or switch's on/off, else the main reading
 * (air temperature first). Wi-Fi signal and uptime only when there is nothing else.
 */
export function primaryChartCapability(device: DeviceSnapshot, chartable: Capability[]): Capability | undefined {
  const has = (c?: Capability) => (c && chartable.includes(c) ? c : undefined)
  const readings = readingCapabilities(device).filter((c) => chartable.includes(c))
  return (
    chartable.find((c) => c.id === 'energy_power:measurement') ??
    has(primaryToggle(device)) ??
    readings.find((c) => c.deviceClass === 'temperature') ??
    readings.find((c) => c.kind === 'measurement') ??
    readings[0] ??
    chartable.find((c) => c.kind === 'on_off') ??
    chartable.find((c) => !isDiagnostic(c)) ??
    chartable[0]
  )
}

/** "Kitchen Strip power", or "Kitchen Strip Fan power" when the part has its own name. */
export function switchLabel(deviceName: string, part: string): string {
  const n = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim()
  return !n(part) || n(deviceName).includes(n(part)) || n(part) === 'relay' || n(part) === 'light' || n(part) === 'switch' ? `${deviceName} power` : `${deviceName} ${part} power`
}
