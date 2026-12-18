import { useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { componentLabel, formatValue } from '../lib/devices'
import { slug } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, prettify } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { AutomationRule, Capability, StateMatch, StateValue } from '../lib/types'
import { ColorPicker, Slider, Switch } from '../components/Controls'
import { PageHeader } from '../components/Shell'

type Action = AutomationRule['actions'][number]

export function AutomationsPage({ home }: { home: HomeState }) {
  const [rules, setRules] = useState<AutomationRule[]>([])
  const [editing, setEditing] = useState<AutomationRule | null>(null)
  const [error, setError] = useState<string>()
  const reload = () => api.automations().then(setRules).catch((e) => setError(e.message))
  useEffect(() => {
    reload()
  }, [])

  const toggle = async (r: AutomationRule) => {
    await api.saveAutomation({ ...r, enabled: !r.enabled })
    reload()
  }

  return (
    <>
      <PageHeader
        title="Automations"
        subtitle="When something happens, make something else happen"
        actions={
          <button type="button" className="btn primary" onClick={() => setEditing(newRule())}>
            <Icon name="plus" size={16} /> New automation
          </button>
        }
      />
      {error && <p className="banner warn">{error}</p>}
      {rules.length === 0 && !editing && (
        <div className="empty glass">
          <Icon name="flow" size={36} />
          <h2>No automations yet</h2>
          <p className="muted">Try “when the hallway sees motion, turn on the LED strip”.</p>
          <button type="button" className="btn primary" onClick={() => setEditing(newRule())}>
            Create your first automation
          </button>
        </div>
      )}
      <div className="rules">
        {rules.map((r) => (
          <article key={r.id} className={`rule glass${r.enabled ? '' : ' disabled'}`} aria-label={r.name || r.id}>
            <div className="rule-head">
              <h3>{r.name || r.id}</h3>
              <Switch checked={r.enabled} label={`${r.name || r.id} enabled`} onChange={() => toggle(r)} />
            </div>
            <p className="rule-sentence">
              <span className="token when">When</span> {describeMatch(home, r.trigger)}
              {r.conditions.length > 0 && (
                <>
                  {' '}
                  <span className="token if">and</span> {r.conditions.map((c) => describeMatch(home, c)).join(', ')}
                </>
              )}{' '}
              <span className="token then">then</span> {r.actions.map((a) => describeAction(home, a)).join(', ')}
            </p>
            <div className="rule-actions">
              <button type="button" className="btn ghost" onClick={() => setEditing(r)}>
                <Icon name="edit" size={16} /> Edit
              </button>
              <button
                type="button"
                className="btn ghost danger"
                aria-label={`Delete ${r.name || r.id}`}
                onClick={() => api.deleteAutomation(r.id).then(reload)}
              >
                <Icon name="trash" size={16} /> Delete
              </button>
            </div>
          </article>
        ))}
      </div>
      {editing && (
        <RuleEditor
          home={home}
          initial={editing}
          isNew={!rules.some((r) => r.id === editing.id)}
          onCancel={() => setEditing(null)}
          onSaved={() => {
            setEditing(null)
            reload()
          }}
        />
      )}
    </>
  )
}

function newRule(): AutomationRule {
  return { id: '', name: '', enabled: true, trigger: { deviceId: '', capabilityId: '' }, conditions: [], actions: [{ deviceId: '', capabilityId: '', value: true }], cooldownMs: 0 }
}

function capOf(home: HomeState, deviceId: string, capabilityId: string): Capability | undefined {
  return home.devices[deviceId]?.descriptor.capabilities.find((c) => c.id === capabilityId)
}

function capLabel(home: HomeState, deviceId: string, c: Capability) {
  const comp = componentLabel(home, deviceId, c.component, home.devices[deviceId]?.descriptor.metadata[`name.${c.component}`])
  const kind: Record<string, string> = { on_off: 'power', brightness: 'brightness', color_rgb: 'colour', color_temp: 'white tone', effect: 'effect', measurement: '', binary_state: '' }
  return [comp, kind[c.kind]].filter(Boolean).join(' ')
}

export function describeMatch(home: HomeState, m: StateMatch): string {
  const cap = capOf(home, m.deviceId, m.capabilityId)
  const who = `${displayName(home, m.deviceId)} ${cap ? capLabel(home, m.deviceId, cap).toLowerCase() : prettify(m.capabilityId)}`
  if (m.equalTo !== undefined) return `${who} becomes ${cap ? formatValue(cap, m.equalTo) : String(m.equalTo)}`
  if (m.above !== undefined && m.below !== undefined) return `${who} is between ${m.above} and ${m.below}`
  if (m.above !== undefined) return `${who} rises above ${m.above}${cap?.unit ? ` ${cap.unit}` : ''}`
  if (m.below !== undefined) return `${who} drops below ${m.below}${cap?.unit ? ` ${cap.unit}` : ''}`
  return who
}

export function describeAction(home: HomeState, a: Action): string {
  const cap = capOf(home, a.deviceId, a.capabilityId)
  const name = displayName(home, a.deviceId)
  const delay = a.delayMs ? ` after ${Math.round(a.delayMs / 1000)}s` : ''
  if (cap?.kind === 'on_off') return `turn ${a.value === true ? 'on' : 'off'} ${name}${delay}`
  return `set ${name} ${cap ? capLabel(home, a.deviceId, cap).toLowerCase() : a.capabilityId} to ${cap ? formatValue(cap, a.value) : String(a.value)}${delay}`
}

function RuleEditor({ home, initial, isNew, onCancel, onSaved }: { home: HomeState; initial: AutomationRule; isNew: boolean; onCancel: () => void; onSaved: () => void }) {
  const [rule, setRule] = useState<AutomationRule>(initial)
  const [error, setError] = useState<string>()
  const devices = useMemo(
    () => Object.values(home.devices).sort((a, b) => displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id))),
    [home],
  )

  const save = async () => {
    if (!rule.name.trim()) return setError('Give the automation a name.')
    if (!rule.trigger.deviceId || !rule.trigger.capabilityId) return setError('Choose what starts the automation.')
    if (rule.actions.some((a) => !a.deviceId || !a.capabilityId)) return setError('Every action needs a device and what to change.')
    const id = isNew ? uniqueId(slug(rule.name)) : rule.id
    try {
      await api.saveAutomation({ ...rule, id, name: rule.name.trim() })
      onSaved()
    } catch (e) {
      setError((e as Error).message)
    }
  }

  return (
    <div className="drawer-backdrop" onClick={onCancel}>
      <aside className="drawer glass wide" role="dialog" aria-modal="true" aria-label={isNew ? 'New automation' : 'Edit automation'} onClick={(e) => e.stopPropagation()}>
        <header className="drawer-head">
          <div className="drawer-title">
            <h2>{isNew ? 'New automation' : 'Edit automation'}</h2>
          </div>
          <button type="button" className="icon-btn" aria-label="Close" onClick={onCancel}>
            <Icon name="close" />
          </button>
        </header>
        <label className="field">
          <span>Name</span>
          <input value={rule.name} placeholder="Hallway motion light" onChange={(e) => setRule({ ...rule, name: e.target.value })} />
        </label>

        <div className="step when">
          <span className="token when">When</span>
          <MatchEditor home={home} devices={devices} value={rule.trigger} onChange={(trigger) => setRule({ ...rule, trigger })} label="Trigger" />
        </div>

        {rule.conditions.map((c, i) => (
          <div className="step if" key={i}>
            <span className="token if">and only if</span>
            <MatchEditor
              home={home}
              devices={devices}
              value={c}
              label={`Condition ${i + 1}`}
              onChange={(v) => setRule({ ...rule, conditions: rule.conditions.map((x, j) => (j === i ? v : x)) })}
            />
            <button type="button" className="icon-btn" aria-label={`Remove condition ${i + 1}`} onClick={() => setRule({ ...rule, conditions: rule.conditions.filter((_, j) => j !== i) })}>
              <Icon name="close" size={16} />
            </button>
          </div>
        ))}
        <button type="button" className="link-btn" onClick={() => setRule({ ...rule, conditions: [...rule.conditions, { deviceId: '', capabilityId: '' }] })}>
          + Add a condition
        </button>

        {rule.actions.map((a, i) => (
          <div className="step then" key={i}>
            <span className="token then">{i === 0 ? 'Then' : 'and'}</span>
            <ActionEditor
              home={home}
              devices={devices}
              value={a}
              index={i}
              onChange={(v) => setRule({ ...rule, actions: rule.actions.map((x, j) => (j === i ? v : x)) })}
            />
            {rule.actions.length > 1 && (
              <button type="button" className="icon-btn" aria-label={`Remove action ${i + 1}`} onClick={() => setRule({ ...rule, actions: rule.actions.filter((_, j) => j !== i) })}>
                <Icon name="close" size={16} />
              </button>
            )}
          </div>
        ))}
        <button type="button" className="link-btn" onClick={() => setRule({ ...rule, actions: [...rule.actions, { deviceId: '', capabilityId: '', value: true }] })}>
          + Add another action
        </button>

        <label className="field inline">
          <span>Wait at least</span>
          <input
            type="number"
            min={0}
            aria-label="Cooldown in seconds"
            value={Math.round(rule.cooldownMs / 1000)}
            onChange={(e) => setRule({ ...rule, cooldownMs: Math.max(0, Number(e.target.value)) * 1000 })}
          />
          <span className="muted">seconds before running again</span>
        </label>

        {error && <p className="banner warn">{error}</p>}
        <div className="drawer-foot">
          <button type="button" className="btn ghost" onClick={onCancel}>
            Cancel
          </button>
          <button type="button" className="btn primary" onClick={save}>
            Save automation
          </button>
        </div>
      </aside>
    </div>
  )
}

function uniqueId(base: string) {
  return `${base}-${Math.random().toString(36).slice(2, 6)}`
}

type DeviceList = HomeState['devices'][string][]

function DeviceCapPicker({
  home,
  devices,
  deviceId,
  capabilityId,
  writableOnly,
  label,
  onChange,
}: {
  home: HomeState
  devices: DeviceList
  deviceId: string
  capabilityId: string
  writableOnly?: boolean
  label: string
  onChange: (deviceId: string, capabilityId: string) => void
}) {
  const eligible = devices.filter((d) => d.descriptor.capabilities.some((c) => !writableOnly || c.writable))
  const caps = home.devices[deviceId]?.descriptor.capabilities.filter((c) => !writableOnly || c.writable) ?? []
  return (
    <>
      <select
        aria-label={`${label} device`}
        value={deviceId}
        onChange={(e) => {
          const first = home.devices[e.target.value]?.descriptor.capabilities.find((c) => !writableOnly || c.writable)
          onChange(e.target.value, first?.id ?? '')
        }}
      >
        <option value="">Choose a device…</option>
        {eligible.map((d) => (
          <option key={d.descriptor.id} value={d.descriptor.id}>
            {displayName(home, d.descriptor.id)}
          </option>
        ))}
      </select>
      {deviceId && (
        <select aria-label={`${label} feature`} value={capabilityId} onChange={(e) => onChange(deviceId, e.target.value)}>
          {caps.map((c) => (
            <option key={c.id} value={c.id}>
              {capLabel(home, deviceId, c)}
            </option>
          ))}
        </select>
      )}
    </>
  )
}

function MatchEditor({ home, devices, value, onChange, label }: { home: HomeState; devices: DeviceList; value: StateMatch; onChange: (m: StateMatch) => void; label: string }) {
  const cap = capOf(home, value.deviceId, value.capabilityId)
  const isBool = cap?.kind === 'on_off' || cap?.kind === 'binary_state'
  const op = value.equalTo !== undefined ? 'equals' : value.below !== undefined ? 'below' : 'above'
  return (
    <div className="step-fields">
      <DeviceCapPicker
        home={home}
        devices={devices}
        label={label}
        deviceId={value.deviceId}
        capabilityId={value.capabilityId}
        onChange={(deviceId, capabilityId) => {
          const c = capOf(home, deviceId, capabilityId)
          const bool = c?.kind === 'on_off' || c?.kind === 'binary_state'
          onChange(bool ? { deviceId, capabilityId, equalTo: true } : { deviceId, capabilityId, above: 0 })
        }}
      />
      {cap && isBool && (
        <select aria-label={`${label} state`} value={String(value.equalTo ?? true)} onChange={(e) => onChange({ deviceId: value.deviceId, capabilityId: value.capabilityId, equalTo: e.target.value === 'true' })}>
          <option value="true">becomes {formatValue(cap, true)}</option>
          <option value="false">becomes {formatValue(cap, false)}</option>
        </select>
      )}
      {cap && !isBool && (
        <>
          <select
            aria-label={`${label} comparison`}
            value={op}
            onChange={(e) => {
              const n = Number(value.above ?? value.below ?? value.equalTo ?? 0)
              const base = { deviceId: value.deviceId, capabilityId: value.capabilityId }
              onChange(e.target.value === 'equals' ? { ...base, equalTo: cap.kind === 'effect' ? String(value.equalTo ?? '') : n } : { ...base, [e.target.value]: n })
            }}
          >
            <option value="above">rises above</option>
            <option value="below">drops below</option>
            <option value="equals">becomes</option>
          </select>
          <input
            aria-label={`${label} value`}
            className="num"
            type={cap.kind === 'effect' ? 'text' : 'number'}
            value={String(value.above ?? value.below ?? value.equalTo ?? '')}
            onChange={(e) => {
              const v = cap.kind === 'effect' ? e.target.value : Number(e.target.value)
              const base = { deviceId: value.deviceId, capabilityId: value.capabilityId }
              onChange(op === 'equals' ? { ...base, equalTo: v } : { ...base, [op]: Number(v) })
            }}
          />
          {cap.unit && <span className="muted">{cap.unit}</span>}
        </>
      )}
    </div>
  )
}

function ActionEditor({ home, devices, value, onChange, index }: { home: HomeState; devices: DeviceList; value: Action; onChange: (a: Action) => void; index: number }) {
  const cap = capOf(home, value.deviceId, value.capabilityId)
  const label = `Action ${index + 1}`
  return (
    <div className="step-fields">
      <DeviceCapPicker
        home={home}
        devices={devices}
        label={label}
        writableOnly
        deviceId={value.deviceId}
        capabilityId={value.capabilityId}
        onChange={(deviceId, capabilityId) => onChange({ ...value, deviceId, capabilityId, value: defaultValue(capOf(home, deviceId, capabilityId)) })}
      />
      {cap && <ValueEditor cap={cap} value={value.value} onChange={(v) => onChange({ ...value, value: v })} label={label} />}
      {cap && (
        <label className="delay">
          <span className="muted">after</span>
          <input
            type="number"
            min={0}
            className="num"
            aria-label={`${label} delay in seconds`}
            value={Math.round((value.delayMs ?? 0) / 1000)}
            onChange={(e) => onChange({ ...value, delayMs: Math.max(0, Number(e.target.value)) * 1000 })}
          />
          <span className="muted">s</span>
        </label>
      )}
    </div>
  )
}

function defaultValue(cap?: Capability): StateValue {
  switch (cap?.kind) {
    case 'brightness':
      return 100
    case 'color_rgb':
      return '#ffd28a'
    case 'color_temp':
      return 300
    case 'effect':
      return cap.options?.[0] ?? ''
    default:
      return true
  }
}

function ValueEditor({ cap, value, onChange, label }: { cap: Capability; value: StateValue; onChange: (v: StateValue) => void; label: string }) {
  switch (cap.kind) {
    case 'on_off':
      return (
        <select aria-label={`${label} value`} value={String(value)} onChange={(e) => onChange(e.target.value === 'true')}>
          <option value="true">turn on</option>
          <option value="false">turn off</option>
        </select>
      )
    case 'brightness':
      return <Slider label="Brightness" unit="%" value={typeof value === 'number' ? value : 100} onCommit={onChange} className="compact" />
    case 'color_temp':
      return <Slider label="White tone" min={cap.min ?? 153} max={cap.max ?? 500} value={typeof value === 'number' ? value : 300} onCommit={onChange} className="compact warmth" />
    case 'color_rgb':
      return <ColorPicker label={`${label} colour`} value={typeof value === 'string' ? value : undefined} onChange={onChange} />
    case 'effect':
      return (
        <select aria-label={`${label} value`} value={String(value)} onChange={(e) => onChange(e.target.value)}>
          {(cap.options ?? []).map((o) => (
            <option key={o}>{o}</option>
          ))}
        </select>
      )
    default:
      return null
  }
}
