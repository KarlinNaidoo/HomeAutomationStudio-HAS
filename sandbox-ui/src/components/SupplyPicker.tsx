import type { SupplyOption } from '../lib/types'
import { fmtAmps, supplyKindLabel } from '../lib/format'

const GROUPS: [string, string][] = [['usb', 'USB'], ['psu', 'DC power supply'], ['mains', 'Mains (in-wall module)'], ['battery', 'Battery']]

export interface Supply { supplyKind: string; supplyVolts: number; supplyMa: number }

export function supplyId(options: SupplyOption[], s: Supply) {
  return options.find((o) => o.kind === s.supplyKind && Math.abs(o.volts - s.supplyVolts) < 0.2 && o.ma === s.supplyMa)?.id ?? 'custom'
}

/** Picks how the build is powered: USB, a 5/12/24 V PSU, a mains module or an 18650 cell. */
export function SupplyPicker({ options, value, onChange, label = 'Power supply' }: {
  options: SupplyOption[]
  value: Supply
  onChange: (s: Supply) => void
  label?: string
}) {
  const id = supplyId(options, value)
  return (
    <label className="field"><span>{label}</span>
      <select value={id} onChange={(e) => {
        const o = options.find((x) => x.id === e.target.value)
        if (o) onChange({ supplyKind: o.kind, supplyVolts: o.volts, supplyMa: o.ma })
      }}>
        {id === 'custom' && <option value="custom">{value.supplyVolts} V {fmtAmps(value.supplyMa / 1000)} ({supplyKindLabel(value.supplyKind)})</option>}
        {GROUPS.map(([kind, name]) => (
          <optgroup key={kind} label={name}>
            {options.filter((o) => o.kind === kind).map((o) => <option key={o.id} value={o.id}>{o.label}</option>)}
          </optgroup>
        ))}
      </select>
    </label>
  )
}
