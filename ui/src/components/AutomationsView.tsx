import { useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import type { AutomationRule, DeviceSnapshot, StateValue } from '../lib/types'

interface Props {
  devices: DeviceSnapshot[]
}

type Op = 'equals' | 'above' | 'below'

export function AutomationsView({ devices }: Props) {
  const [rules, setRules] = useState<AutomationRule[]>([])
  const [error, setError] = useState<string>()

  const reload = () => api.automations().then(setRules).catch((e) => setError(String(e.message ?? e)))
  useEffect(() => {
    reload()
  }, [])

  const options = useMemo(
    () =>
      devices.flatMap((d) =>
        d.descriptor.capabilities.map((c) => ({
          key: `${d.descriptor.id}|${c.id}`,
          label: `${d.descriptor.name} · ${c.id}`,
          writable: c.writable,
          kind: c.kind,
        })),
      ),
    [devices],
  )

  const [name, setName] = useState('')
  const [trigger, setTrigger] = useState('')
  const [op, setOp] = useState<Op>('equals')
  const [triggerValue, setTriggerValue] = useState('true')
  const [action, setAction] = useState('')
  const [actionValue, setActionValue] = useState('true')

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setError(undefined)
    if (!trigger || !action || !name.trim()) {
      setError('Give it a name, a trigger and an action.')
      return
    }
    const [tDev, tCap] = trigger.split('|')
    const [aDev, aCap] = action.split('|')
    const rule: AutomationRule = {
      id: slug(name),
      name: name.trim(),
      enabled: true,
      trigger: {
        deviceId: tDev,
        capabilityId: tCap,
        ...(op === 'equals' ? { equalTo: parseValue(triggerValue) } : { [op]: Number(triggerValue) }),
      },
      conditions: [],
      actions: [{ deviceId: aDev, capabilityId: aCap, value: parseValue(actionValue) }],
      cooldownMs: 0,
    }
    try {
      await api.saveAutomation(rule)
      setName('')
      await reload()
    } catch (err) {
      setError((err as Error).message)
    }
  }

  const label = (deviceId: string, capabilityId: string) =>
    options.find((o) => o.key === `${deviceId}|${capabilityId}`)?.label ?? `${deviceId} · ${capabilityId}`

  return (
    <div className="automations">
      <form className="card" onSubmit={save} aria-label="New automation">
        <h3>New automation</h3>
        <label className="row">
          <span>Name</span>
          <input value={name} onChange={(e) => setName(e.target.value)} placeholder="Hallway motion light" />
        </label>
        <label className="row">
          <span>When</span>
          <select aria-label="Trigger" value={trigger} onChange={(e) => setTrigger(e.target.value)}>
            <option value="">Choose a sensor or state…</option>
            {options.map((o) => (
              <option key={o.key} value={o.key}>
                {o.label}
              </option>
            ))}
          </select>
        </label>
        <div className="row">
          <select aria-label="Comparison" value={op} onChange={(e) => setOp(e.target.value as Op)}>
            <option value="equals">becomes</option>
            <option value="above">rises above</option>
            <option value="below">drops below</option>
          </select>
          <input aria-label="Trigger value" value={triggerValue} onChange={(e) => setTriggerValue(e.target.value)} />
        </div>
        <label className="row">
          <span>Then set</span>
          <select aria-label="Action" value={action} onChange={(e) => setAction(e.target.value)}>
            <option value="">Choose something to control…</option>
            {options
              .filter((o) => o.writable)
              .map((o) => (
                <option key={o.key} value={o.key}>
                  {o.label}
                </option>
              ))}
          </select>
        </label>
        <label className="row">
          <span>To</span>
          <input aria-label="Action value" value={actionValue} onChange={(e) => setActionValue(e.target.value)} />
        </label>
        {error ? <p className="error">{error}</p> : null}
        <button type="submit" className="primary">
          Save automation
        </button>
      </form>

      <ul className="rule-list">
        {rules.length === 0 ? <li className="muted">No automations yet.</li> : null}
        {rules.map((r) => (
          <li key={r.id} className="card">
            <div className="row">
              <strong>{r.name || r.id}</strong>
              <button type="button" onClick={() => api.deleteAutomation(r.id).then(reload)} aria-label={`Delete ${r.name || r.id}`}>
                Delete
              </button>
            </div>
            <p className="muted">
              When {label(r.trigger.deviceId, r.trigger.capabilityId)} {describe(r.trigger)} → {r.actions
                .map((a) => `${label(a.deviceId, a.capabilityId)} = ${JSON.stringify(a.value)}`)
                .join(', ')}
            </p>
          </li>
        ))}
      </ul>
    </div>
  )
}

export function parseValue(raw: string): StateValue {
  const t = raw.trim()
  if (t === 'true' || t.toLowerCase() === 'on') return true
  if (t === 'false' || t.toLowerCase() === 'off') return false
  if (t !== '' && !Number.isNaN(Number(t))) return Number(t)
  return t
}

export function slug(s: string) {
  return (
    s
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-|-$/g, '') || 'automation'
  )
}

function describe(m: AutomationRule['trigger']) {
  if (m.equalTo !== undefined) return `becomes ${JSON.stringify(m.equalTo)}`
  if (m.above !== undefined) return `rises above ${m.above}`
  if (m.below !== undefined) return `drops below ${m.below}`
  return ''
}
