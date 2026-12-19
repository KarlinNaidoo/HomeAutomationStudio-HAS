import { useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { formatDay, formatDayOfMonth, formatKwh, formatMoney, formatPower, formatWeekday, monthlyEstimateKwh } from '../lib/format'
import { labelWithTag } from '../lib/devices'
import type { HomeState } from '../lib/homeState'
import { displayName } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { useHistory } from '../lib/useHistory'
import type { EnergySummary } from '../lib/types'
import { BarChart } from '../components/charts/BarChart'
import { LineChart } from '../components/charts/LineChart'
import { DataTable } from '../components/charts/DataTable'
import { PageHeader, StatTile } from '../components/Shell'
import { Segmented } from '../components/Controls'

export function EnergyPage({ home, onOpen }: { home: HomeState; onOpen: (id: string) => void }) {
  const [days, setDays] = useState<'7' | '30'>('7')
  const [summary, setSummary] = useState<EnergySummary>()
  const [error, setError] = useState<string>()
  const [showTable, setShowTable] = useState(false)

  useEffect(() => {
    let cancelled = false
    const load = () =>
      api
        .energy(Number(days))
        .then((s) => !cancelled && (setSummary(s), setError(undefined)))
        .catch((e) => !cancelled && setError(e.message))
    load()
    const t = setInterval(load, 15_000)
    return () => {
      cancelled = true
      clearInterval(t)
    }
  }, [days])

  const totals = useMemo(() => {
    if (!summary) return []
    const byDate = new Map<string, number>()
    for (const m of summary.meters) for (const d of m.days) byDate.set(d.date, (byDate.get(d.date) ?? 0) + d.kwh)
    return [...byDate.entries()].sort(([a], [b]) => a.localeCompare(b))
  }, [summary])

  const periodKwh = totals.reduce((s, [, v]) => s + v, 0)
  const monthlyKwh = monthlyEstimateKwh(totals)
  // Every day in the series counts, including days with zero use.
  const daysWithData = totals.length
  const currency = summary?.currency ?? home.config.settings.currency
  const tariff = summary?.tariffPerKwh ?? home.config.settings.tariffPerKwh
  const livePower = Object.values(home.devices).reduce((s, d) => s + (typeof d.state['energy_power:measurement'] === 'number' ? (d.state['energy_power:measurement'] as number) : 0), 0)
  const biggest = visibleMeters(home, summary?.meters ?? []).slice().sort((a, b) => (b.powerW ?? 0) - (a.powerW ?? 0))[0]

  return (
    <>
      <PageHeader
        title="Energy"
        subtitle={`Estimated at ${formatMoney(tariff, currency)} per kWh · change it in Settings`}
        actions={<Segmented label="Period" value={days} onChange={setDays} options={[{ value: '7', label: '7 days' }, { value: '30', label: '30 days' }]} />}
      />
      {error && <p className="banner warn">Energy data isn’t available right now: {error}</p>}
      <div className="hero glass">
        <div>
          <span className="stat-label">Using right now</span>
          <span className="hero-value">{formatPower(livePower)}</span>
          <span className="muted">{biggest && (biggest.powerW ?? 0) > 0 ? `Mostly ${meterName(home, biggest)}` : 'Nothing big is running'}</span>
        </div>
        <div className="hero-side">
          <StatTile icon="bolt" label="Today" value={formatKwh(summary?.todayKwh ?? 0)} sub={formatMoney(summary?.todayCost ?? 0, currency)} />
          <StatTile icon="clock" label={`Last ${days} days`} value={formatKwh(periodKwh)} sub={formatMoney(periodKwh * tariff, currency)} />
          <StatTile
            icon="sparkle"
            label="Monthly estimate"
            value={formatMoney(monthlyKwh * tariff, currency)}
            sub={daysWithData > 0 ? `${formatKwh(monthlyKwh)} · from ${daysWithData} day${daysWithData === 1 ? '' : 's'} of data` : 'no data yet'}
          />
        </div>
      </div>

      <section className="panel glass">
        <div className="section-head">
          <h2>Daily use</h2>
          <button type="button" className="link-btn" onClick={() => setShowTable((s) => !s)} aria-expanded={showTable}>
            {showTable ? 'Hide table' : 'Show as table'}
          </button>
        </div>
        {totals.length === 0 ? (
          <p className="chart-empty">No energy meters yet. A Sonoff POW (or any device reporting kWh) shows up here.</p>
        ) : (
          <BarChart
            label="Daily energy use in kWh"
            height={230}
            highlight={summary?.today}
            formatValue={formatKwh}
            bars={totals.map(([date, kwh]) => ({
              key: date,
              value: kwh,
              label: Number(days) <= 7 ? formatWeekday(date) : formatDayOfMonth(date),
            }))}
          />
        )}
        {showTable && <DataTable valueLabel="kWh" rows={totals.map(([d, v]) => ({ label: formatDay(d), value: `${formatKwh(v)} (${formatMoney(v * tariff, currency)})` }))} />}
      </section>

      <div className="grid-2">
        {visibleMeters(home, summary?.meters ?? []).map((m) => (
          <MeterCard key={m.deviceId} home={home} meter={m} currency={currency} tariff={tariff} onOpen={onOpen} />
        ))}
      </div>
    </>
  )
}

type Meter = EnergySummary['meters'][number]

/**
 * Meters worth a card: an offline meter named like an online one (a replaced board, an old simulator) is left out
 * when it has no energy in the range, so "Geyser (offline)" doesn't sit next to the real Geyser.
 */
export function visibleMeters(home: Pick<HomeState, 'devices' | 'config'>, meters: Meter[]): Meter[] {
  const key = (id: string, fallback: string) => (home.devices[id] ? displayName(home, id) : (home.config.devices[id]?.name ?? fallback)).trim().toLowerCase()
  const onlineNames = new Set(meters.filter((m) => home.devices[m.deviceId]?.online).map((m) => key(m.deviceId, m.name)))
  return meters.filter((m) => {
    if (home.devices[m.deviceId]?.online) return true
    const hasData = m.days.some((d) => d.kwh > 0)
    return hasData || !onlineNames.has(key(m.deviceId, m.name))
  })
}

/** The meter's name as the user knows it, tagged when two meters share a name. */
function meterName(home: HomeState, meter: EnergySummary['meters'][number]): string {
  return home.devices[meter.deviceId] ? labelWithTag(home, meter.deviceId) : (home.config.devices[meter.deviceId]?.name ?? meter.name)
}

function MeterCard({
  home,
  meter,
  currency,
  tariff,
  onOpen,
}: {
  home: HomeState
  meter: EnergySummary['meters'][number]
  currency: string
  tariff: number
  onOpen: (id: string) => void
}) {
  const live = home.devices[meter.deviceId]?.state['energy_power:measurement']
  const { points } = useHistory(meter.deviceId, 'energy_power:measurement', 24, live)
  const today = meter.days[meter.days.length - 1]?.kwh ?? 0
  return (
    <section className="panel glass">
      <div className="section-head">
        <button type="button" className="meter-title" onClick={() => onOpen(meter.deviceId)}>
          <Icon name="geyser" />
          <h2>{meterName(home, meter)}</h2>
        </button>
        <span className="muted">
          {typeof live === 'number' ? formatPower(live) : '–'} now · {formatKwh(today)} ({formatMoney(today * tariff, currency)}) today
        </span>
      </div>
      <LineChart points={points} label="Power" formatValue={formatPower} height={170} step />
    </section>
  )
}
