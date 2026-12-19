import { Suspense, lazy, useState } from 'react'
import type { BoardSpec, Catalog, CircuitPlan, DeviceConfig, DeviceView, StripPlan } from '../lib/types'
import { railColor, stripProfile, stripState } from '../lib/circuit'
import { fmtAmps as fmtA, withMm2 } from '../lib/format'
import { Schematic } from './Schematic'

const Build3D = lazy(() => import('./Build3D'))

export type DesignTab = 'power' | 'schematic' | '3d' | 'bom'

export const DESIGN_TABS: [DesignTab, string][] = [['power', 'Power plan'], ['schematic', 'Schematic'], ['3d', '3D build'], ['bom', 'Parts list']]

/** Power plan, flat schematic, 3D build and bill of materials for one design. */
export function CircuitPanel({ plan, config, board, catalog, device, tab }: {
  plan: CircuitPlan
  config: Pick<DeviceConfig, 'board' | 'parts' | 'supplyKind' | 'supplyVolts' | 'supplyMa' | 'name'>
  board: BoardSpec
  catalog: Catalog
  device?: DeviceView
  tab: DesignTab
}) {
  if (tab === 'schematic') return <Schematic model={plan.schematic} strips={plan.strips} />
  if (tab === '3d') {
    return (
      <Suspense fallback={<p className="muted small pad">Loading the 3D view…</p>}>
        <Build3D config={config} plan={plan} board={board} parts={catalog.parts} device={device} />
      </Suspense>
    )
  }
  if (tab === 'bom') return <Bom plan={plan} />
  return <PowerPlan plan={plan} device={device} />
}

function PowerPlan({ plan, device }: { plan: CircuitPlan; device?: DeviceView }) {
  const live = device?.circuit
  return (
    <div className="power-plan">
      <div className="power-tree">
        {plan.rails.map((r, i) => {
          const now = live?.railLoadA[r.id]
          const pct = r.capacityA > 0 ? Math.min(100, (r.peakA / r.capacityA) * 100) : 100
          const nowPct = now != null && r.capacityA > 0 ? Math.min(100, (now / r.capacityA) * 100) : null
          const over = r.capacityA > 0 && r.peakA > r.capacityA
          return (
            <div key={r.id} className={`rail ${r.fedFrom ? 'child' : ''}`} style={{ ['--rail' as string]: railColor(r.volts) }}>
              {i > 0 && <span className="rail-arrow" aria-hidden>↳</span>}
              <div className="rail-body">
                <div className="rail-head">
                  <strong>{r.label}</strong>
                  <span className="muted small">{r.sourceRef ? `${r.sourceRef} · ` : ''}{r.source}</span>
                </div>
                <div className="power-bar" role="meter" aria-label={`${r.label} load`} aria-valuenow={r.peakA} aria-valuemax={r.capacityA}>
                  <span className={`peak ${over ? 'over' : ''}`} style={{ width: `${pct}%` }} />
                  {nowPct != null && <span className="now" style={{ width: `${nowPct}%` }} />}
                </div>
                <p className="small">
                  Peak {fmtA(r.peakA)} of {r.capacityA > 0 ? fmtA(r.capacityA) : 'nothing'}
                  {now != null && <> · now {fmtA(now)}</>}
                  {r.loads.length > 0 && <span className="muted"> · feeds {r.loads.join(', ')}</span>}
                </p>
              </div>
            </div>
          )
        })}
      </div>
      {live?.overload && <p className="hint bad small">Overloaded right now: {live.overload}. The board browns out.</p>}
      {plan.runtime && <p className="hint small">{plan.runtime}</p>}
      {plan.strips.map((s) => <StripCard key={s.partId} s={s} device={device} liveEnd={live?.stripEndVolts[s.partId]} />)}
    </div>
  )
}

function StripCard({ s, device, liveEnd }: { s: StripPlan; device?: DeviceView; liveEnd?: number }) {
  const st = device ? stripState(device, s.partId) : null
  return (
    <div className="strip-card">
      <div className="rail-head">
        <strong>{s.name}</strong>
        <span className="muted small">{s.chip} · {s.leds} LEDs · {s.lengthM} m · {s.volts} V</span>
      </div>
      {s.workable === false && <p className="hint bad small">This strip can&apos;t work as wired: the voltage collapses before the far end. Add power feeds, use thicker feed wire or a higher-voltage strip.</p>}
      <dl className="facts small">
        <div><dt>Full white</dt><dd>{fmtA(s.peakA)} ({Math.round(s.peakA * s.volts)} W)</dd></div>
        <div><dt>Fed from one end</dt><dd className={s.dropUnfedV > s.volts - s.minVolts ? 'bad-text' : ''}>far end at {(s.volts - s.dropUnfedV).toFixed(2)} V</dd></div>
        <div><dt>Power feeds</dt><dd>{s.feeds}{s.feeds !== s.recommendedFeeds ? ` (recommended ${s.recommendedFeeds})` : ''} at {s.feedAtM.map((m) => `${m} m`).join(', ')}</dd></div>
        <div><dt>Feed wire</dt><dd>{withMm2(s.feedWire)}, {s.fuse} fuse each</dd></div>
        <div><dt>Worst end</dt><dd className={s.endVolts < s.minVolts ? 'bad-text' : 'ok-text'}>{s.endVolts} V (min {s.minVolts} V)</dd></div>
        {s.brightnessCapPct != null && <div><dt>Supply limit</dt><dd className="warn-text">{s.psus > 1 ? `split over ${s.psus} PSUs (common GND, separate V+) or cap brightness at ${s.brightnessCapPct}%` : `use a bigger PSU or cap brightness at ${s.brightnessCapPct}%`}</dd></div>}
        <div><dt>Data line</dt><dd>{s.data} {s.dataFix}</dd></div>
        <div><dt>Repeaters?</dt><dd>Not for length: every pixel re-sends the data. Long strips need power injection; long data cables need the fix above.</dd></div>
      </dl>
      <VoltageChart s={s} level={st?.on ? st.level : null} liveEnd={liveEnd} />
    </div>
  )
}

/** Voltage along the strip at full white (and at the live level), against the minimum the pixels need. */
export function VoltageChart({ s, level, liveEnd }: { s: StripPlan; level: number | null; liveEnd?: number }) {
  const [hover, setHover] = useState<number | null>(null)
  const W = 560, H = 170, L = 40, R = 12, T = 14, B = 28
  const full = stripProfile(s, 1)
  const now = level != null ? stripProfile(s, level) : null
  const lo = Math.min(s.minVolts - 0.3, ...full.map((p) => p.v)) - 0.1
  const hi = s.volts + 0.1
  const x = (m: number) => L + (m / s.lengthM) * (W - L - R)
  const y = (v: number) => T + ((hi - v) / (hi - lo)) * (H - T - B)
  const path = (pts: { x: number; v: number }[]) => pts.map((p, i) => `${i ? 'L' : 'M'}${x(p.x).toFixed(1)},${y(p.v).toFixed(1)}`).join('')
  const ticks = [lo, (lo + hi) / 2, hi].map((v) => Math.round(v * 10) / 10)
  const hp = hover != null ? full[hover] : null
  return (
    <figure className="vchart">
      <figcaption className="small muted">Voltage along the strip at full white{now ? ' and now' : ''}</figcaption>
      <svg viewBox={`0 0 ${W} ${H}`} width="100%" role="img" aria-label={`Voltage along ${s.name}`}
        onMouseMove={(e) => {
          const r = (e.currentTarget as SVGSVGElement).getBoundingClientRect()
          const m = (((e.clientX - r.left) / r.width) * W - L) / (W - L - R)
          setHover(m < 0 || m > 1 ? null : Math.round(m * (full.length - 1)))
        }}
        onMouseLeave={() => setHover(null)}>
        {ticks.map((t) => (
          <g key={t}>
            <line x1={L} x2={W - R} y1={y(t)} y2={y(t)} stroke="rgba(255,255,255,0.07)" />
            <text x={L - 6} y={y(t) + 4} textAnchor="end" className="axis">{t.toFixed(1)}</text>
          </g>
        ))}
        <line x1={L} x2={W - R} y1={y(s.minVolts)} y2={y(s.minVolts)} stroke="#e66" strokeDasharray="4 4" />
        <text x={W - R} y={y(s.minVolts) - 4} textAnchor="end" className="axis">min {s.minVolts} V</text>
        {s.feedAtM.map((m) => <line key={m} x1={x(m)} x2={x(m)} y1={T} y2={H - B} stroke="rgba(255,255,255,0.18)" />)}
        <path d={path(full)} fill="none" stroke="#338ced" strokeWidth={2} />
        {now && <path d={path(now)} fill="none" stroke="#e76624" strokeWidth={2} />}
        <text x={L} y={H - 8} className="axis">0 m</text>
        <text x={W - R} y={H - 8} textAnchor="end" className="axis">{s.lengthM} m</text>
        {hp && (
          <g>
            <line x1={x(hp.x)} x2={x(hp.x)} y1={T} y2={H - B} stroke="rgba(255,255,255,0.4)" />
            <circle cx={x(hp.x)} cy={y(hp.v)} r={4} fill="#338ced" stroke="#0f1320" strokeWidth={2} />
            <text x={Math.min(W - 120, x(hp.x) + 8)} y={T + 12} className="axis">{hp.x.toFixed(2)} m · {hp.v.toFixed(2)} V</text>
          </g>
        )}
      </svg>
      <div className="legend small">
        <span><i style={{ background: '#338ced' }} />Full white</span>
        {now && <span><i style={{ background: '#e76624' }} />Now{liveEnd != null ? ` (end ${liveEnd} V)` : ''}</span>}
        <span className="muted">Vertical lines: power feed points</span>
      </div>
    </figure>
  )
}

function Bom({ plan }: { plan: CircuitPlan }) {
  const rows = plan.bom.filter((b) => b.qty > 0)
  const csv = ['Ref,Qty,Part,Spec,Why', ...rows.map((b) => [b.ref, b.qty, withMm2(b.name), withMm2(b.spec), withMm2(b.why)].map((c) => `"${String(c).replace(/"/g, '""')}"`).join(','))].join('\n')
  return (
    <div className="bom">
      <table className="readings">
        <thead><tr><th>Ref</th><th>Qty</th><th>Part</th><th>Why it&apos;s needed</th></tr></thead>
        <tbody>
          {rows.map((b, i) => (
            <tr key={i} className={b.added ? 'added' : ''}>
              <td className="mono small">{b.ref}</td>
              <td className="mono">{b.qty}</td>
              <td><strong>{withMm2(b.name)}</strong><span className="muted small block">{withMm2(b.spec)}</span></td>
              <td className="small">{b.category === 'option' ? <span className="tag">alternative</span> : b.added && <span className="tag">added by planner</span>} {withMm2(b.why)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <a className="btn small" download="bill-of-materials.csv" href={`data:text/csv;charset=utf-8,${encodeURIComponent(csv)}`}>Download CSV</a>
    </div>
  )
}
