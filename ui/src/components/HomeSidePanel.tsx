import { componentLabel, deviceIcon, deviceSummary, formatValue, isAirTemperature, primaryToggle, readingCapabilities, staleHint, wifiSignal } from '../lib/devices'
import { ACTIVITY_ICON } from '../lib/homeState'
import { formatDecimal, formatMoney, formatNumber, formatPower, formatTemperature, formatTime } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { activityText, displayName, effectiveValue, isPending } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { Climate } from '../lib/rooms'
import { useHistory } from '../lib/useHistory'
import { usePowerHistory } from '../lib/usePowerHistory'
import type { DeviceSnapshot, EnergySummary, StateValue } from '../lib/types'
import { LineChart } from './charts/LineChart'
import { Switch } from './Controls'
import { SignalBars } from './SignalBars'

const activityIcon = ACTIVITY_ICON

function Kpi({ label, value, icon }: { label: string; value: string; icon: string }) {
  return (
    <div className="kpi glass-inset">
      <span className="kpi-label">
        <Icon name={icon} size={14} />
        {label}
      </span>
      <span className="kpi-value">{value}</span>
    </div>
  )
}

const deg = (v?: number) => (v === undefined ? '–' : `${formatDecimal(v, 1, 1)} °C`)
const pct = (v?: number) => (v === undefined ? '–' : `${Math.round(v)} %`)

/** Right-hand panel when no room is selected: the whole house at a glance. */
export function HouseOverview({
  home,
  indoor,
  powerW,
  meterIds,
  energy,
  onOpen,
}: {
  home: HomeState
  indoor: Climate
  powerW: number
  meterIds: string[]
  energy?: EnergySummary
  onOpen: (id: string) => void
}) {
  const power = usePowerHistory(meterIds, powerW)
  return (
    <div className="side-body" aria-label="House overview">
      <div className="side-head">
        <div>
          <span className="eyebrow">Overview</span>
          <h2>{home.config.settings.homeName}</h2>
        </div>
      </div>
      <div className="kpis">
        <Kpi icon="thermometer" label="Indoors" value={deg(indoor.temperature)} />
        <Kpi icon="droplet" label="Humidity" value={pct(indoor.humidity)} />
        <Kpi icon="bolt" label="Power now" value={formatPower(powerW)} />
        <Kpi icon="clock" label="Cost today" value={energy ? formatMoney(energy.todayCost, energy.currency) : '–'} />
      </div>
      <section className="side-section">
        <h3>Power · last 24 h</h3>
        {power.status === 'unavailable' ? (
          <p className="muted">History isn’t recording right now.</p>
        ) : meterIds.length === 0 ? (
          <p className="muted">Add a plug or switch with power metering to see usage here.</p>
        ) : (
          <LineChart points={power.points} label="Power" formatValue={formatPower} height={150} step />
        )}
      </section>
      <section className="side-section">
        <h3>Recent activity</h3>
        <ul className="feed">
          {home.activity.length === 0 && <li className="muted">Nothing has happened yet.</li>}
          {home.activity.slice(0, 8).map((a) => (
            <li key={a.id} className={`feed-item ${a.kind}`}>
              <Icon name={activityIcon[a.kind]} size={14} />
              {a.deviceId ? (
                <button type="button" className="link-btn" onClick={() => onOpen(a.deviceId!)}>
                  {activityText(home, a)}
                </button>
              ) : (
                <span>{activityText(home, a)}</span>
              )}
              <time className="muted">{formatTime(a.at)}</time>
            </li>
          ))}
        </ul>
      </section>
    </div>
  )
}

function findSensor(devices: DeviceSnapshot[], deviceClass: string) {
  for (const d of devices) {
    const c = d.descriptor.capabilities.find((x) => x.kind === 'measurement' && x.deviceClass === deviceClass && (deviceClass !== 'temperature' || isAirTemperature(d, x)))
    if (c) return { device: d, capability: c }
  }
  return undefined
}

function SensorChart({ home, devices, deviceClass, label, unit, color }: { home: HomeState; devices: DeviceSnapshot[]; deviceClass: string; label: string; unit: string; color: string }) {
  const sensor = findSensor(devices, deviceClass)
  if (!sensor) return null
  return <SensorChartInner home={home} deviceId={sensor.device.descriptor.id} capabilityId={sensor.capability.id} label={label} unit={unit} color={color} />
}

function SensorChartInner({ home, deviceId, capabilityId, label, unit, color }: { home: HomeState; deviceId: string; capabilityId: string; label: string; unit: string; color: string }) {
  const { points, status } = useHistory(deviceId, capabilityId, 24, effectiveValue(home, deviceId, capabilityId))
  return (
    <section className="side-section">
      <h3>
        {label} · last 24 h
      </h3>
      {status === 'unavailable' ? (
        <p className="muted">History isn’t recording right now.</p>
      ) : (
        <LineChart points={points} label={label} formatValue={(v) => `${unit.startsWith('°') ? formatTemperature(v) : formatNumber(v)} ${unit}`} height={140} color={color} />
      )}
    </section>
  )
}

/** Right-hand panel for one room: climate, 24 h charts and its devices. */
export function RoomPanel({
  home,
  name,
  icon,
  devices,
  climate,
  onClose,
  onOpen,
  onCommand,
}: {
  home: HomeState
  name: string
  icon: string
  devices: DeviceSnapshot[]
  climate: Climate
  onClose: () => void
  onOpen: (id: string) => void
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void
}) {
  return (
    <div className="side-body" role="region" aria-label={`${name} details`}>
      <div className="side-head">
        <span className="side-icon">
          <Icon name={icon} size={20} />
        </span>
        <div>
          <span className="eyebrow">Room</span>
          <h2>{name}</h2>
        </div>
        <button type="button" className="icon-btn" onClick={onClose} aria-label="Back to house overview">
          <Icon name="close" />
        </button>
      </div>
      <div className="kpis three">
        <Kpi icon="thermometer" label="Temperature" value={deg(climate.temperature)} />
        <Kpi icon="droplet" label="Humidity" value={pct(climate.humidity)} />
        <Kpi icon="sun" label="Light" value={climate.lux === undefined ? '–' : `${Math.round(climate.lux)} lx`} />
      </div>
      <SensorChart key={`t-${name}`} home={home} devices={devices} deviceClass="temperature" label="Temperature" unit="°C" color="var(--series-1)" />
      <SensorChart key={`h-${name}`} home={home} devices={devices} deviceClass="humidity" label="Humidity" unit="%" color="var(--series-2)" />
      <RoomReadings home={home} devices={devices} />
      <section className="side-section">
        <h3>Devices</h3>
        <ul className="device-rows">
          {devices.length === 0 && <li className="muted">No devices in this room yet.</li>}
          {devices.map((d) => {
            const id = d.descriptor.id
            const dn = displayName(home, id)
            const t = primaryToggle(d)
            return (
              <li key={id} className="device-row">
                <button type="button" className="device-row-open" onClick={() => onOpen(id)} aria-label={`Open ${dn}`}>
                  <span className="tile-icon small">
                    <Icon name={deviceIcon(d, home.config.devices[id]?.icon)} size={16} />
                  </span>
                  <span className="device-row-text">
                    <strong>{dn}</strong>
                    <span className="muted">{deviceSummary(home, d)}</span>
                  </span>
                </button>
                {d.online && wifiSignal(d) !== undefined && <SignalBars dbm={wifiSignal(d)} showValue={false} />}
                <span className={`pill ${!d.online ? 'bad' : staleHint(d) ? 'warn' : 'ok'}`} title={staleHint(d)}>
                  {!d.online ? 'Offline' : staleHint(d) ? 'Quiet' : 'Online'}
                </span>
                {t && (
                  <Switch
                    small
                    checked={effectiveValue(home, id, t.id) === true}
                    label={`${dn} power`}
                    disabled={!d.online}
                    pending={isPending(home, id, t.id)}
                    onChange={(v) => onCommand(id, t.id, v)}
                  />
                )}
              </li>
            )
          })}
        </ul>
      </section>
    </div>
  )
}

/** Every reading the room's devices report (pressure, soil, pipe temperatures...), labelled with the device's own names. */
function RoomReadings({ home, devices }: { home: HomeState; devices: DeviceSnapshot[] }) {
  const rows = devices.flatMap((d) =>
    readingCapabilities(d).map((c) => ({
      key: c.id + d.descriptor.id,
      deviceId: d.descriptor.id,
      label: componentLabel(home, d.descriptor.id, c.component, d.descriptor.metadata[`name.${c.component}`]),
      device: displayName(home, d.descriptor.id),
      value: d.online ? formatValue(c, effectiveValue(home, d.descriptor.id, c.id)) : 'Offline',
    })),
  )
  if (rows.length === 0) return null
  return (
    <section className="side-section">
      <h3>All readings</h3>
      <dl className="readings-list">
        {rows.map((r) => (
          <div key={r.key} className="readings-row">
            <dt>
              {r.label}
              <span className="muted"> · {r.device}</span>
            </dt>
            <dd>{r.value}</dd>
          </div>
        ))}
      </dl>
    </section>
  )
}
