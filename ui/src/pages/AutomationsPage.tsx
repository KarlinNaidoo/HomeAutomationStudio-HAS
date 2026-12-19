import { useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { componentLabel, formatValue, friendlyLabel, labelWithTag, primaryToggle, withoutStaleDuplicates } from '../lib/devices'
import { formatWhen, parseDecimal, slug, uniqueId } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { displayName, prettify } from '../lib/homeState'
import { Icon } from '../lib/icons'
import {
  delayUnit,
  describeSchedule,
  formatDelay,
  MAX_DELAY_MS,
  MAX_SUN_OFFSET_MIN,
  normaliseDays,
  parseTime,
  triggerType,
  UNIT_MS,
  WEEK,
  WEEKDAYS,
  WEEKENDS,
  type DelayUnit,
  type TriggerType,
} from '../lib/schedule'
import type { AutomationRule, Capability, StateMatch, StateValue, Trigger } from '../lib/types'
import { ColorPicker, Segmented, Slider, Switch } from '../components/Controls'
import { PageHeader } from '../components/Shell'
import { ConfirmButton } from '../components/ConfirmButton'
import { Portal } from '../components/Portal'

type Action = AutomationRule['actions'][number]

export function AutomationsPage({ home, onChanged }: { home: HomeState; onChanged?: () => void }) {
  // The list lives in the shared home state (loaded once per page load, refreshed when the hub says it changed).
  // Without a shared loader (tests, embedding) the page loads it itself.
  const [local, setLocal] = useState<AutomationRule[]>()
  const rules = home.automations ?? local ?? []
  const [editing, setEditing] = useState<AutomationRule | null>(null)
  const [error, setError] = useState<string>()
  const loadLocal = () =>
    api
      .automations()
      .then(setLocal)
      .catch((e) => setError(e.message))
  useEffect(() => {
    if (!home.automations) loadLocal()
  }, [])
  const reload = () => (onChanged && home.automations ? onChanged() : void loadLocal())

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

  const geyser = findGeyser(home)
  const hasGeyserTimer = rules.some((r) => /^geyser timer/i.test(r.name))
  const [creating, setCreating] = useState(false)
  // Two schedule rules (on, then off), both saved on the hub: an "off" can't be lost to a restart the way a 2 h delayed
  // action inside one rule could.
  const createGeyserTimer = async () => {
    if (!geyser || creating) return
    setCreating(true)
    const [on, off] = geyserTimer(geyser.deviceId, geyser.capabilityId, rules.map((r) => r.id))
    try {
      await api.saveAutomation(on)
      try {
        await api.saveAutomation(off)
      } catch (e) {
        await api.deleteAutomation(on.id).catch(() => {})
        throw e
      }
      setError(undefined)
    } catch (e) {
      setError(`Couldn’t create the geyser timer: ${(e as Error).message}`)
    } finally {
      setCreating(false)
    }
    reload()
  }

  return (
    <>
      <PageHeader
        title="Automations"
        subtitle="When something happens, or at a set time, make something else happen"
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
      {geyser && !hasGeyserTimer && !editing && (
        <div className="templates" aria-label="Quick start">
          <span className="muted">Quick start:</span>
          <button type="button" className="btn small" disabled={creating} onClick={createGeyserTimer}>
            <Icon name="clock" size={14} /> Geyser timer
            <span className="muted">· on 04:00, off 06:00 on weekdays</span>
          </button>
        </div>
      )}
      {rules.length === 0 && !editing && (
        <div className="empty glass">
          <Icon name="flow" size={36} />
          <h2>No automations yet</h2>
          <p className="muted">Try “when the hallway sees motion, turn on the LED strip”, or “every weekday at 04:00, turn on the geyser”.</p>
          <button type="button" className="btn primary" onClick={() => setEditing(newRule())}>
            Create your first automation
          </button>
        </div>
      )}
      <div className="rules">
        {rules.map((r) => {
          const missing = missingDeviceIds(home, r)
          const title = r.name || r.id
          return (
            <article key={r.id} className={`rule glass${r.enabled ? '' : ' disabled'}${missing.length ? ' broken' : ''}`} aria-label={title}>
              <div className="rule-head">
                <h3>{title}</h3>
                <Switch checked={r.enabled} label={`${title} enabled`} onChange={() => toggle(r)} />
              </div>
              <RuleSentence home={home} rule={r} />
              <p className="rule-meta muted">
                <Icon name="clock" size={13} /> {r.lastRunAt ? `Last ran ${formatWhen(r.lastRunAt)}` : 'Never ran'}
                {r.needsLocation && (
                  <span className="pill warn" title="Sunrise and sunset need your home’s location. Until it is set, this automation doesn’t run.">
                    <Icon name="alert" size={12} /> Needs location · <a href="#/settings">Settings</a>
                  </span>
                )}
                {missing.length > 0 && (
                  <span className="pill bad" title="A device this automation uses was forgotten or replaced. Edit it, pause it or delete it.">
                    <Icon name="alert" size={12} /> {missing.length === 1 ? 'Device missing' : `${missing.length} devices missing`}
                  </span>
                )}
              </p>
              <div className="rule-actions">
                <button type="button" className="btn ghost" onClick={() => setEditing(r)}>
                  <Icon name="edit" size={16} /> Edit
                </button>
                <ConfirmButton label={`Delete ${title}`} question={`Delete “${title}”?`} confirmLabel="Delete" onConfirm={() => remove(r)}>
                  <Icon name="trash" size={16} /> Delete
                </ConfirmButton>
              </div>
            </article>
          )
        })}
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

/** Device ids the rule uses that the hub no longer knows (as reported by the hub, else as seen here). */
export function missingDeviceIds(home: HomeState, r: AutomationRule): string[] {
  if (r.missingDevices) return r.missingDevices
  if (Object.keys(home.devices).length === 0) return []
  const ids = [r.trigger, ...r.conditions, ...r.actions].map((m) => m.deviceId).filter(Boolean)
  return [...new Set(ids)].filter((id) => !home.devices[id])
}

function RuleSentence({ home, rule }: { home: HomeState; rule: AutomationRule }) {
  const missing = missingDeviceIds(home, rule)
  if (triggerType(rule.trigger) !== 'device') return <p className="rule-sentence">{describeRule(home, rule, missing)}</p>
  return (
    <p className="rule-sentence">
      <span className="token when">When</span> {describeMatch(home, rule.trigger, 'trigger', missing)}
      {rule.conditions.length > 0 && (
        <>
          {' '}
          <span className="token if">and</span> {rule.conditions.map((c) => describeMatch(home, c, 'condition', missing)).join(', ')}
        </>
      )}{' '}
      <span className="token then">then</span> {rule.actions.map((a) => describeAction(home, a, missing)).join(', ')}
    </p>
  )
}

/** The whole rule as one sentence: "Every weekday at 04:00, turn on Geyser, turn off Geyser after 2 h". */
export function describeRule(home: HomeState, r: AutomationRule, missing: string[] = []): string {
  const conds = r.conditions.map((c) => describeMatch(home, c, 'condition', missing)).join(' and ')
  const acts = r.actions.map((a) => describeAction(home, a, missing)).join(', ')
  if (triggerType(r.trigger) === 'device') return `When ${describeMatch(home, r.trigger, 'trigger', missing)}${conds ? ` and ${conds}` : ''}, ${acts}`
  return `${describeSchedule(r.trigger)}${conds ? `, if ${conds}` : ''}, ${acts}`
}

function newRule(): AutomationRule {
  return { id: '', name: '', enabled: true, trigger: { deviceId: '', capabilityId: '' }, conditions: [], actions: [{ deviceId: '', capabilityId: '', value: true }], cooldownMs: 0 }
}

const GEYSER = /geyser|boiler|water ?heater|hot ?water/i

/** A switchable geyser (by name, model or icon), for the "Geyser timer" quick start. */
export function findGeyser(home: HomeState): { deviceId: string; capabilityId: string } | undefined {
  for (const d of Object.values(home.devices)) {
    const id = d.descriptor.id
    const text = [displayName(home, id), d.descriptor.name, d.descriptor.model, home.config.devices[id]?.icon === 'geyser' ? 'geyser' : ''].filter(Boolean).join(' ')
    const toggle = primaryToggle(d)
    if (toggle && GEYSER.test(text)) return { deviceId: id, capabilityId: toggle.id }
  }
  return undefined
}

/** On at 04:00 and off at 06:00 on weekdays: two schedule rules, so the "off" never depends on a pending delay. */
export function geyserTimer(deviceId: string, capabilityId: string, takenIds: string[] = []): [AutomationRule, AutomationRule] {
  const rule = (suffix: 'on' | 'off', time: string, value: boolean): AutomationRule => ({
    id: uniqueId(`geyser-timer-${suffix}`, takenIds),
    name: `Geyser timer: ${suffix}`,
    enabled: true,
    trigger: { deviceId: '', capabilityId: '', time, days: [...WEEKDAYS] },
    conditions: [],
    actions: [{ deviceId, capabilityId, value }],
    cooldownMs: 0,
  })
  return [rule('on', '04:00', true), rule('off', '06:00', false)]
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

/**
 * capLabel for use mid-sentence: generic words are lowercased ("Hall sensor temp"), proper names a person
 * gave a part keep their capitals ("Hallway Sensor Front Door", not "front door").
 */
function sentenceCapLabel(home: HomeState, deviceId: string, c: Capability): string {
  const label = capLabel(home, deviceId, c)
  const custom = !!home.config.devices[deviceId]?.componentNames?.[c.component]
  const properWords = label.split(/\s+/).filter((w) => /^[A-Z][a-z]/.test(w)).length
  return custom || properWords >= 2 ? label : lowerFirst(label)
}

const MISSING = 'Missing device'

/** The device's name, or "Missing device" when the hub no longer knows it. */
function deviceWord(home: HomeState, deviceId: string, missing: string[]): string {
  if (missing.includes(deviceId) || (Object.keys(home.devices).length > 0 && !home.devices[deviceId])) return MISSING
  return displayName(home, deviceId)
}

export function describeMatch(home: HomeState, m: StateMatch, role: 'trigger' | 'condition' = 'trigger', missing: string[] = []): string {
  const cap = capOf(home, m.deviceId, m.capabilityId)
  const name = deviceWord(home, m.deviceId, missing)
  const who = name === MISSING ? MISSING : `${name} ${cap ? sentenceCapLabel(home, m.deviceId, cap) : prettify(m.capabilityId)}`
  const unit = cap?.unit ? ` ${cap.unit}` : ''
  const cond = role === 'condition'
  if (m.equalTo !== undefined) return `${who} ${cond ? 'is' : 'becomes'} ${cap ? formatValue(cap, m.equalTo) : String(m.equalTo)}`
  if (m.above !== undefined && m.below !== undefined) return `${who} is between ${m.above} and ${m.below}${unit}`
  if (m.above !== undefined) return `${who} ${cond ? 'is above' : 'rises above'} ${m.above}${unit}`
  if (m.below !== undefined) return `${who} ${cond ? 'is below' : 'drops below'} ${m.below}${unit}`
  return who
}

export function describeAction(home: HomeState, a: Action, missing: string[] = []): string {
  const cap = capOf(home, a.deviceId, a.capabilityId)
  const name = deviceWord(home, a.deviceId, missing)
  const delay = a.delayMs ? ` after ${formatDelay(a.delayMs)}` : ''
  if (name === MISSING) return `change ${MISSING}${delay}`
  if (cap?.kind === 'on_off') return `turn ${a.value === true ? 'on' : 'off'} ${name}${delay}`
  return `set ${name} ${cap ? sentenceCapLabel(home, a.deviceId, cap) : a.capabilityId} to ${cap ? formatValue(cap, a.value) : String(a.value)}${delay}`
}

/** Lowercases the first letter only, so device names keep their capitals ("Hall Sensor"). */
const lowerFirst = (s: string) => s.charAt(0).toLowerCase() + s.slice(1)

const incomplete = (m: { deviceId: string; capabilityId: string }) => !m.deviceId || !m.capabilityId

/** Why a number doesn't fit the capability, or undefined when it does. */
export function valueProblem(cap: Capability | undefined, v: StateValue | undefined, what: string): string | undefined {
  if (!cap || v === undefined || v === null) return undefined
  if (cap.kind === 'on_off' || cap.kind === 'binary_state') return typeof v === 'boolean' ? undefined : `${what} must be on or off.`
  if (cap.kind === 'color_rgb' || cap.kind === 'effect') return undefined
  if (typeof v !== 'number' || !Number.isFinite(v)) return `${what} must be a number.`
  const min = cap.kind === 'brightness' ? (cap.min ?? 0) : cap.min
  const max = cap.kind === 'brightness' ? (cap.max ?? 100) : cap.max
  const unit = cap.kind === 'brightness' ? '%' : cap.unit ? ` ${cap.unit}` : ''
  if (min !== undefined && max !== undefined && (v < min || v > max)) return `${what} must be between ${min}${unit} and ${max}${unit}.`
  if (min !== undefined && v < min) return `${what} must be at least ${min}${unit}.`
  if (max !== undefined && v > max) return `${what} must be at most ${max}${unit}.`
  return undefined
}

/** Why the rule can't be saved yet, or undefined when it can. Pass `home` to also check values against each device. */
export function ruleProblem(rule: AutomationRule, home?: HomeState): string | undefined {
  if (!rule.name.trim()) return 'Give the automation a name.'
  if (rule.name.trim().length > 80) return 'Keep the name under 80 characters.'
  const type = triggerType(rule.trigger)
  if (type === 'device' && incomplete(rule.trigger)) return 'Choose what starts the automation.'
  if (type === 'time' && !parseTime(rule.trigger.time ?? '')) return 'Enter the time as hours and minutes, 24 h (for example 04:00 or 18:30).'
  if (type === 'sun') {
    const off = rule.trigger.offsetMinutes ?? 0
    if (!Number.isFinite(off) || Math.abs(off) > MAX_SUN_OFFSET_MIN) return 'Sunrise and sunset can be shifted by at most 12 hours.'
    if (home && (home.config.settings.latitude == null || home.config.settings.longitude == null))
      return 'Sunrise and sunset need your home’s location. Add it in Settings.'
  }
  if (rule.conditions.some(incomplete)) return 'Every condition needs a device and what to check. Finish it or remove it.'
  if (rule.actions.length === 0) return 'Add at least one action.'
  if (rule.actions.some(incomplete)) return 'Every action needs a device and what to change.'
  for (const [i, a] of rule.actions.entries()) {
    const d = a.delayMs ?? 0
    if (!Number.isFinite(d) || d < 0) return `Action ${i + 1}: the wait can’t be negative.`
    if (d > MAX_DELAY_MS) return `Action ${i + 1}: the wait can be at most 24 hours.`
    if (home) {
      const p = valueProblem(capOf(home, a.deviceId, a.capabilityId), a.value, `Action ${i + 1}: the value`)
      if (p) return p
    }
  }
  if (home) {
    for (const [i, m] of [rule.trigger, ...rule.conditions].entries()) {
      if (type !== 'device' && i === 0) continue
      const what = i === 0 ? 'The trigger value' : `Condition ${i}: the value`
      const cap = capOf(home, m.deviceId, m.capabilityId)
      for (const v of [m.equalTo, m.above, m.below]) {
        if (typeof v === 'number' && !Number.isFinite(v)) return `${what} must be a number.`
        if (cap?.kind === 'brightness' || cap?.kind === 'color_temp') {
          const p = valueProblem(cap, v, what)
          if (p) return p
        }
      }
    }
  }
  if (!Number.isFinite(rule.cooldownMs) || rule.cooldownMs < 0) return 'The wait before running again can’t be negative.'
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
  const type = triggerType(rule.trigger)
  const setType = (t: TriggerType) => {
    if (t === type) return
    const keepDays = normaliseDays(rule.trigger.days)
    const trigger: Trigger =
      t === 'time'
        ? { deviceId: '', capabilityId: '', time: '07:00', days: keepDays }
        : t === 'sun'
          ? { deviceId: '', capabilityId: '', sun: 'sunset', offsetMinutes: 0, days: keepDays }
          : { deviceId: '', capabilityId: '' }
    setRule({ ...rule, trigger })
  }
  const devices = useMemo(
    () =>
      // An offline device named exactly like an online one is a stale duplicate: hide it unless this rule uses it.
      withoutStaleDuplicates(home, Object.values(home.devices), inUse).sort((a, b) =>
        displayName(home, a.descriptor.id).localeCompare(displayName(home, b.descriptor.id)),
      ),
    [home, inUse.join('|')],
  )
  // Commands to an offline device would fail: actions only offer online devices, plus any this rule already uses.
  const actionDevices = useMemo(() => devices.filter((d) => d.online || inUse.includes(d.descriptor.id)), [devices, inUse.join('|')])
  const problem = ruleProblem(rule, home)
  // Validation problems update live once the user tried to save; otherwise show what the hub said.
  const message = attempted && problem ? problem : error
  const hint = (m: { deviceId: string; capabilityId: string }, text: string) => (attempted && incomplete(m) ? text : undefined)
  const scheduleHint = attempted && type !== 'device' ? problem && /time|sunrise|sunset|location/i.test(problem) ? problem : undefined : undefined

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
    const t = rule.trigger
    const trigger: Trigger =
      type === 'time'
        ? { deviceId: '', capabilityId: '', time: parseTime(t.time ?? ''), days: normaliseDays(t.days) }
        : type === 'sun'
          ? { deviceId: '', capabilityId: '', sun: t.sun, offsetMinutes: Math.round(t.offsetMinutes ?? 0), days: normaliseDays(t.days) }
          : { deviceId: t.deviceId, capabilityId: t.capabilityId, equalTo: t.equalTo, above: t.above, below: t.below }
    setSaving(true)
    try {
      await api.saveAutomation({ ...rule, id, name: rule.name.trim(), trigger })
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
        <div className="field">
          <label htmlFor="automation-name">Name</label>
          <input id="automation-name" value={rule.name} maxLength={80} placeholder="Hallway motion light" onChange={(e) => setRule({ ...rule, name: e.target.value })} />
        </div>

        <Segmented
          label="What starts it"
          value={type}
          onChange={setType}
          options={[
            { value: 'device', label: 'When a device changes' },
            { value: 'time', label: 'At a time' },
            { value: 'sun', label: 'Sunrise or sunset' },
          ]}
        />

        {type === 'device' ? (
          <Step className="when" hint={hint(rule.trigger, 'Choose a device and what to watch.')}>
            <span className="token when">When</span>
            <MatchEditor home={home} devices={devices} value={rule.trigger} onChange={(trigger) => setRule({ ...rule, trigger })} label="Trigger" />
          </Step>
        ) : (
          <Step className="when" hint={scheduleHint}>
            <span className="token when">{type === 'time' ? 'At' : 'When'}</span>
            <ScheduleEditor home={home} value={rule.trigger} onChange={(trigger) => setRule({ ...rule, trigger })} />
          </Step>
        )}

        {rule.conditions.map((c, i) => (
          <Step className="if" key={i} hint={hint(c, 'Choose a device and what to check, or remove this condition.')}>
            <span className="token if">and only if</span>
            <MatchEditor
              home={home}
              devices={devices}
              role="condition"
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
              devices={actionDevices}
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
            aria-label="Wait before running again, in seconds"
            value={Math.round(rule.cooldownMs / 1000)}
            onChange={(e) => setRule({ ...rule, cooldownMs: Math.max(0, Number(e.target.value) || 0) * 1000 })}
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
            {pickerLabel(home, d)}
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

/** The device's name for a picker, marked "(offline)" when it is offline. */
export function pickerLabel(home: HomeState, d: HomeState['devices'][string]): string {
  const label = labelWithTag(home, d.descriptor.id)
  return d.online || /\(offline\)$/.test(label) ? label : `${label} (offline)`
}

function MatchEditor({
  home,
  devices,
  value,
  onChange,
  label,
  role = 'trigger',
}: {
  home: HomeState
  devices: DeviceList
  value: StateMatch
  onChange: (m: StateMatch) => void
  label: string
  role?: 'trigger' | 'condition'
}) {
  const cond = role === 'condition'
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
          <option value="true">
            {cond ? 'is' : 'becomes'} {formatValue(cap, true)}
          </option>
          <option value="false">
            {cond ? 'is' : 'becomes'} {formatValue(cap, false)}
          </option>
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
            <option value="above">{cond ? 'is above' : 'rises above'}</option>
            <option value="below">{cond ? 'is below' : 'drops below'}</option>
            <option value="equals">{cond ? 'is' : 'becomes'}</option>
          </select>
          <input
            aria-label={`${label} value`}
            className="num"
            type="text"
            inputMode={cap.kind === 'effect' ? 'text' : 'decimal'}
            value={String(value.above ?? value.below ?? value.equalTo ?? '').replace(/^NaN$/, '')}
            onChange={(e) => {
              // Accepts a decimal comma (21,5) or point (21.5).
              const v = cap.kind === 'effect' ? e.target.value : e.target.value.trim() === '' ? 0 : parseDecimal(e.target.value)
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
      {cap && <DelayEditor label={label} value={value.delayMs ?? 0} onChange={(delayMs) => onChange({ ...value, delayMs })} />}
    </div>
  )
}

/** "after [2] [hours]": up to 24 h. Out-of-range values are kept so the editor can explain the problem. */
function DelayEditor({ label, value, onChange }: { label: string; value: number; onChange: (ms: number) => void }) {
  const [unit, setUnit] = useState<DelayUnit>(() => delayUnit(value))
  const amount = value / UNIT_MS[unit]
  const tooLong = value > MAX_DELAY_MS
  return (
    <span className={`delay${tooLong || value < 0 ? ' invalid' : ''}`}>
      <span className="muted">after</span>
      <input
        type="number"
        min={0}
        max={MAX_DELAY_MS / UNIT_MS[unit]}
        className="num"
        aria-label={`${label} delay`}
        aria-invalid={tooLong || value < 0 || undefined}
        value={Number.isInteger(amount) ? amount : Number(amount.toFixed(2))}
        onChange={(e) => onChange(Math.round((Number(e.target.value) || 0) * UNIT_MS[unit]))}
      />
      <select aria-label={`${label} delay unit`} value={unit} onChange={(e) => {
        const u = e.target.value as DelayUnit
        setUnit(u)
        onChange(Math.round(amount * UNIT_MS[u]))
      }}>
        <option value="s">seconds</option>
        <option value="min">minutes</option>
        <option value="h">hours</option>
      </select>
    </span>
  )
}

/** Time of day (24 h) or sunrise/sunset, plus the days it runs on. */
function ScheduleEditor({ home, value, onChange }: { home: HomeState; value: Trigger; onChange: (t: Trigger) => void }) {
  const isSun = triggerType(value) === 'sun'
  const [text, setText] = useState(value.time ?? '')
  useEffect(() => setText(value.time ?? ''), [value.time])
  const days = normaliseDays(value.days)
  const everyDay = days.length === 0
  const has = (d: number) => everyDay || days.includes(d)
  const toggleDay = (d: number) => {
    const current = everyDay ? WEEK.map((w) => w.day) : days
    const next = current.includes(d) ? current.filter((x) => x !== d) : [...current, d]
    // Unticking every day isn't "never": keep at least the one tapped.
    onChange({ ...value, days: next.length === 0 ? [d] : normaliseDays(next) })
  }
  const preset = (p: number[]) => onChange({ ...value, days: p })
  const same = (a: number[]) => a.length === days.length && a.every((x) => days.includes(x))
  const off = Math.round(value.offsetMinutes ?? 0)
  const noLocation = home.config.settings.latitude == null || home.config.settings.longitude == null
  return (
    <div className="step-fields schedule">
      {isSun ? (
        <>
          <input
            type="number"
            className="num"
            min={0}
            max={MAX_SUN_OFFSET_MIN}
            aria-label="Minutes before or after"
            value={Math.abs(off)}
            onChange={(e) => onChange({ ...value, offsetMinutes: (off < 0 ? -1 : 1) * Math.abs(Number(e.target.value) || 0) })}
          />
          <span className="muted">min</span>
          <select aria-label="Before or after" value={off < 0 ? 'before' : 'after'} onChange={(e) => onChange({ ...value, offsetMinutes: (e.target.value === 'before' ? -1 : 1) * Math.abs(off) })}>
            <option value="before">before</option>
            <option value="after">after</option>
          </select>
          <select aria-label="Sunrise or sunset" value={value.sun} onChange={(e) => onChange({ ...value, sun: e.target.value as Trigger['sun'] })}>
            <option value="sunrise">sunrise</option>
            <option value="sunset">sunset</option>
          </select>
          {noLocation && (
            <p className="muted schedule-note">
              Sunrise and sunset need your home’s location: <a href="#/settings">add it in Settings</a>.
            </p>
          )}
        </>
      ) : (
        <input
          className="time-input"
          aria-label="Time (24 h)"
          inputMode="numeric"
          placeholder="04:00"
          maxLength={5}
          value={text}
          onChange={(e) => {
            setText(e.target.value)
            onChange({ ...value, time: parseTime(e.target.value) ?? e.target.value })
          }}
          onBlur={() => {
            const t = parseTime(text)
            if (t) setText(t)
          }}
        />
      )}
      <div className="day-picker">
        <div className="day-chips" role="group" aria-label="Days">
          {WEEK.map((w) => (
            <button key={w.day} type="button" className={`chip day${has(w.day) ? ' on' : ''}`} aria-pressed={has(w.day)} aria-label={w.long} onClick={() => toggleDay(w.day)}>
              {w.short}
            </button>
          ))}
        </div>
        <div className="day-presets">
          <button type="button" className={`link-btn${everyDay ? ' current' : ''}`} onClick={() => preset([])}>
            Every day
          </button>
          <button type="button" className={`link-btn${same(WEEKDAYS) ? ' current' : ''}`} onClick={() => preset([...WEEKDAYS])}>
            Weekdays
          </button>
          <button type="button" className={`link-btn${same(WEEKENDS) ? ' current' : ''}`} onClick={() => preset([...WEEKENDS])}>
            Weekends
          </button>
        </div>
      </div>
      <p className="muted schedule-note">{describeSchedule({ ...value, time: parseTime(value.time ?? '') ?? value.time })}</p>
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
