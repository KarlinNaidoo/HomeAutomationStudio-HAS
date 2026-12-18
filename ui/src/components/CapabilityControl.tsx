import { useEffect, useState } from 'react'
import type { Capability, StateValue } from '../lib/types'

interface Props {
  capability: Capability
  value: StateValue | undefined
  disabled: boolean
  onChange: (value: StateValue) => void
}

const kindLabel: Partial<Record<Capability['kind'], string>> = {
  brightness: 'Brightness',
  color_rgb: 'Colour',
  color_temp: 'White tone',
  effect: 'Effect',
}

export function CapabilityControl({ capability: c, value, disabled, onChange }: Props) {
  switch (c.kind) {
    case 'on_off':
      return (
        <button
          type="button"
          role="switch"
          aria-checked={value === true}
          aria-label={`${c.component} power`}
          className={`switch ${value === true ? 'on' : ''}`}
          disabled={disabled || !c.writable}
          onClick={() => onChange(!(value === true))}
        >
          <span className="knob" />
        </button>
      )
    case 'brightness':
    case 'color_temp':
      return (
        <Slider
          label={kindLabel[c.kind]!}
          min={c.min ?? 0}
          max={c.max ?? 100}
          unit={c.kind === 'brightness' ? '%' : ''}
          value={typeof value === 'number' ? value : undefined}
          disabled={disabled || !c.writable}
          onCommit={onChange}
        />
      )
    case 'color_rgb':
      return (
        <label className="row">
          <span>Colour</span>
          <input
            type="color"
            aria-label={`${c.component} colour`}
            value={typeof value === 'string' ? value : '#ffffff'}
            disabled={disabled || !c.writable}
            onChange={(e) => onChange(e.target.value)}
          />
        </label>
      )
    case 'effect':
      return (
        <label className="row">
          <span>Effect</span>
          <select
            aria-label={`${c.component} effect`}
            value={typeof value === 'string' ? value : ''}
            disabled={disabled || !c.writable}
            onChange={(e) => onChange(e.target.value)}
          >
            {(c.options ?? []).map((o) => (
              <option key={o}>{o}</option>
            ))}
          </select>
        </label>
      )
    case 'measurement':
      return (
        <span className="reading" data-testid={`reading-${c.id}`}>
          {typeof value === 'number' ? formatNumber(value) : '–'}
          {c.unit ? <small> {c.unit}</small> : null}
        </span>
      )
    case 'binary_state':
      return (
        <span className={`badge ${value === true ? 'active' : ''}`}>
          {value === true ? activeWord(c.deviceClass) : idleWord(c.deviceClass)}
        </span>
      )
    default:
      return null
  }
}

function Slider(props: {
  label: string
  min: number
  max: number
  unit: string
  value: number | undefined
  disabled: boolean
  onCommit: (v: number) => void
}) {
  // Local value while dragging; commit on release so we do not flood the device.
  const [local, setLocal] = useState<number | undefined>(props.value)
  const [dragging, setDragging] = useState(false)
  useEffect(() => {
    if (!dragging) setLocal(props.value)
  }, [props.value, dragging])
  const v = local ?? props.min
  return (
    <label className="row">
      <span>{props.label}</span>
      <input
        type="range"
        aria-label={props.label}
        min={props.min}
        max={props.max}
        value={v}
        disabled={props.disabled}
        onPointerDown={() => setDragging(true)}
        onChange={(e) => setLocal(Number(e.target.value))}
        onPointerUp={() => {
          setDragging(false)
          props.onCommit(v)
        }}
        onKeyUp={() => props.onCommit(v)}
      />
      <output>
        {Math.round(v)}
        {props.unit}
      </output>
    </label>
  )
}

export function formatNumber(v: number): string {
  if (Math.abs(v) >= 100) return Math.round(v).toString()
  return (Math.round(v * 10) / 10).toString()
}

function activeWord(deviceClass?: string) {
  return deviceClass === 'motion' ? 'Motion' : deviceClass === 'door' || deviceClass === 'window' ? 'Open' : 'On'
}
function idleWord(deviceClass?: string) {
  return deviceClass === 'motion' ? 'Clear' : deviceClass === 'door' || deviceClass === 'window' ? 'Closed' : 'Off'
}
