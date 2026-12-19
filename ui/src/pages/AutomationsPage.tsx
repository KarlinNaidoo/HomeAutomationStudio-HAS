import { useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { componentLabel, formatValue, friendlyLabel, labelWithTag, withoutStaleDuplicates } from '../lib/devices'
import { slug, uniqueId } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, prettify } from '../lib/homeState'
import { Icon } from '../lib/icons'
import type { AutomationRule, Capability, StateMatch, StateValue } from '../lib/types'
import { ColorPicker, Slider, Switch } from '../components/Controls'
import { PageHeader } from '../components/Shell'
import { ConfirmButton } from '../components/ConfirmButton'
import { Portal } from '../components/Portal'

type Action = AutomationRule['actions'][number]

export function AutomationsPage({ home, onChanged }: { home: HomeState; onChanged?: () => void }) {
  const [rules, setRules] = useState<AutomationRule[]>([])
  const [editing, setEditing] = useState<AutomationRule | null>(null)
  const [error, setError] = useState<string>()
  const reload = () =>
    api
      .automations()
      .then((r) => {
        setRules(r)
        onChanged?.()
      })
      .catch((e) => setError(e.message))
  useEffect(() => {
    reload()
  }, [])

  const toggle = async (r: AutomationRule) => {
    try {
      await api.saveAutomation({ ...r, enabled: !r.enabled })
      setError(undefined)
    } catch (e) {
      setError(`Couldn’t ${r.enabled ? 'pause' : 'resume'} “${r.name || r.id}”: ${(e as Error).message}`)
    }
    reload()
  }
  const remove = async (r: AutomationRule) => {
    try {
      await api.deleteAutomation(r.id)
      setError(undefined)
    } catch (e) {
      setError(`Couldn’t delete “${r.name || r.id}”: ${(e as Error).message}`)
    }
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
      {error && (
        <p className="banner warn" role="alert">
          {error}
        </p>
      )}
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
              <ConfirmButton label={`Delete ${r.name || r.id}`} question={`Delete “${r.name || r.id}”?`} confirmLabel="Delete" onConfirm={() => remove(r)}>
                <Icon name="trash" size={16} /> Delete
              </ConfirmButton>
            </div>
          </article>
        ))}
      </div>
      {editing && (
        <RuleEditor
          home={home}
          initial={editing}
          isNew={!rules.some((r) => r.id === editing.id)}
          takenIds={rules.map((r) => r.id)}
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

const KIND_WORD: Record<string, string> = { on_off: 'power', brightness: 'brightness', color_rgb: 'colour', color_temp: 'white tone', effect: 'effect', measurement: '', binary_state: '' }
const norm = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim()

/**
 * What a capability is called next to its device. A component named like the device itself
 * ("Bedside Lamp" on Bedside Lamp, "Cabinet Strip" on Kitchen Cabinet Strip) is left out, so we say
 * "Bedside Lamp power", never "Bedside Lamp bedside lamp power".
 */
export function capLabel(home: HomeState, deviceId: string, c: Capability): string {
  const comp = componentLabel(home, deviceId, c.component, home.devices[deviceId]?.descriptor.metadata[`name.${c.component}`])
  const word = KIND_WORD[c.kind] ?? ''
  const a = norm(comp)
  const b = norm(displayName(home, deviceId))
  if (a && b && (b.includes(a) || a.includes(b))) {
    const only = word || (c.deviceClass ? friendlyLabel(c.deviceClass).toLowerCase() : '')
    return only ? only.charAt(0).toUpperCase() + only.slice(1) : comp
  }
  return [comp, word].filter(Boolean).join(' ')
}

export function describeMatch(home: HomeState, m: StateMatch): string {
  const cap = capOf(home, m.deviceId, m.capabilityId)
  const who = `${displayName(home, m.deviceId)} ${cap ? lowerFirst(capLabel(home, m.deviceId, cap)) : prettify(m.capabilityId)}`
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
  return `set ${name} ${cap ? lowerFirst(capLabel(home, a.deviceId, cap)) : a.capabilityId} to ${cap ? formatValue(cap, a.value) : String(a.value)}${delay}`
}

/** Lowercases the first letter only, so device names keep their capitals ("Hall Sensor"). */
const lowerFirst = (s: string) => s.charAt(0).toLowerCase() + s.slice(1)

const incomplete = (m: { deviceId: string; capabilityId: string }) => !m.deviceId || !m.capabilityId

/** Why the rule can't be saved yet, or undefined when it can. */
export function ruleProblem(rule: AutomationRule): string | undefined {
  if (!rule.name.trim()) return 'Give the automation a name.'
  if (incomplete(rule.trigger)) return 'Choose what starts the automation.'
  if (rule.conditions.some(incomplete)) return 'Every condition needs a device and what to check. Finish it or remove it.'
  if (rule.actions.length === 0) return 'Add at least one action.'
  if (rule.actions.some(incomplete)) return 'Every action needs a device and what to change.'
  return undefined
}

function RuleEditor({
  home,
  initial,
  isNew,
  takenIds,
  onCancel,
  onSaved,
}: {
  home: HomeState
  initial: AutomationRule
  isNew: boolean
  takenIds: string[]
  onCancel: () => void
  onSaved: () => void
}) {
  const [rule, setRule] = useState<AutomationRule>(initial)
  const [error, setError] = useState<string>()
  const [attempted, setAttempted] = useState(false)
  const [saving, setSaving] = useState(false)
  const inUse = [rule.trigger, ...rule.conditions, ...rule.actions].map((m) => m.deviceId).filter(Boolean)
  const devices = useMemo(
    () =>
      // An offline device named exactly like an online one is a stale duplicate: hide it unless this rule uses it.
      withoutStaleDuplicates(home, Object.values(home.devices), inUse).sort((a, b) =>
        displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id)),
      ),
    [home, inUse.join('|')],
  )
  const problem = ruleProblem(rule)
  // Validation problems update live once the user tried to save; otherwise show what the hub said.
  const message = attempted && problem ? problem : error
  const hint = (m: { deviceId: string; capabilityId: string }, text: string) => (attempted && incomplete(m) ? text : undefined)

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onCancel()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onCancel])

  const save = async () => {
    setAttempted(true)
    setError(undefined)
    if (problem) return
    const id = isNew ? uniqueId(slug(rule.name), takenIds) : rule.id
    setSaving(true)
    try {
      await api.saveAutomation({ ...rule, id, name: rule.name.trim() })
      onSaved()
    } catch (e) {
      setError(`The hub didn’t save this automation: ${(e as Error).message}`)
    } finally {
      setSaving(false)
    }
  }

  return (
    <Portal>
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

        <Step className="when" hint={hint(rule.trigger, 'Choose a device and what to watch.')}>
          <span className="token when">When</span>
          <MatchEditor home={home} devices={devices} value={rule.trigger} onChange={(trigger) => setRule({ ...rule, trigger })} label="Trigger" />
        </Step>

        {rule.conditions.map((c, i) => (
          <Step className="if" key={i} hint={hint(c, 'Choose a device and what to check, or remove this condition.')}>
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
          </Step>
        ))}
        <button type="button" className="link-btn" onClick={() => setRule({ ...rule, conditions: [...rule.conditions, { deviceId: '', capabilityId: '' }] })}>
          + Add a condition
        </button>

        {rule.actions.map((a, i) => (
          <Step className="then" key={i} hint={hint(a, 'Choose a device and what to change.')}>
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
          </Step>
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

        {message && (
          <p className="banner warn" role="alert">
            {message}
          </p>
        )}
        <div className="drawer-foot">
          <button type="button" className="btn ghost" onClick={onCancel}>
            Cancel
          </button>
          <button type="button" className="btn primary" onClick={save} disabled={saving} aria-disabled={!!problem || undefined}>
            {saving ? 'Saving…' : 'Save automation'}
          </button>
        </div>
      </aside>
    </div>
    </Portal>
  )
}

function Step({ className, hint, children }: { className: string; hint?: string; children: React.ReactNode }) {
  return (
    <div className={`step ${className}${hint ? ' invalid' : ''}`}>
      {children}
      {hint && <p className="step-hint">{hint}</p>}
    </div>
  )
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
            {labelWithTag(home, d.descriptor.id)}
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
