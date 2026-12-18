import { useEffect, useState } from 'react'

export function Switch({
  checked,
  onChange,
  label,
  disabled,
  pending,
  small,
}: {
  checked: boolean
  onChange: (v: boolean) => void
  label: string
  disabled?: boolean
  pending?: boolean
  small?: boolean
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={checked}
      aria-label={label}
      aria-busy={pending || undefined}
      className={`switch${checked ? ' on' : ''}${pending ? ' pending' : ''}${small ? ' small' : ''}`}
      disabled={disabled}
      onClick={(e) => {
        e.stopPropagation()
        onChange(!checked)
      }}
    >
      <span className="knob" />
    </button>
  )
}

/** Slider that previews locally while dragging and commits once on release, so devices are not flooded. */
export function Slider({
  label,
  value,
  min = 0,
  max = 100,
  unit = '',
  disabled,
  onCommit,
  className = '',
}: {
  label: string
  value: number | undefined
  min?: number
  max?: number
  unit?: string
  disabled?: boolean
  onCommit: (v: number) => void
  className?: string
}) {
  const [local, setLocal] = useState<number | undefined>(value)
  const [dragging, setDragging] = useState(false)
  useEffect(() => {
    if (!dragging) setLocal(value)
  }, [value, dragging])
  const v = local ?? min
  const pct = ((v - min) / (max - min || 1)) * 100
  const commit = () => {
    setDragging(false)
    if (v !== value) onCommit(v)
  }
  return (
    <label className={`slider ${className}`}>
      <span className="slider-head">
        <span>{label}</span>
        <output>
          {Math.round(v)}
          {unit}
        </output>
      </span>
      <input
        type="range"
        aria-label={label}
        min={min}
        max={max}
        value={v}
        disabled={disabled}
        style={{ ['--pct' as string]: `${pct}%` }}
        onPointerDown={() => setDragging(true)}
        onChange={(e) => setLocal(Number(e.target.value))}
        onPointerUp={commit}
        onKeyUp={commit}
      />
    </label>
  )
}

const SWATCHES = ['#ffffff', '#ffd28a', '#ff6b4a', '#ff3d7f', '#b15cff', '#4f8cff', '#2ed1ff', '#3ccf8e', '#f5e663']

export function ColorPicker({ value, onChange, disabled, label }: { value?: string; onChange: (hex: string) => void; disabled?: boolean; label: string }) {
  return (
    <div className="color-picker" role="group" aria-label={label}>
      {SWATCHES.map((c) => (
        <button
          key={c}
          type="button"
          className={`swatch${value?.toLowerCase() === c ? ' selected' : ''}`}
          style={{ background: c }}
          aria-label={`Set colour ${c}`}
          aria-pressed={value?.toLowerCase() === c}
          disabled={disabled}
          onClick={() => onChange(c)}
        />
      ))}
      <label className="swatch custom" title="Custom colour">
        <input type="color" aria-label={`${label} custom`} value={value ?? '#ffffff'} disabled={disabled} onChange={(e) => onChange(e.target.value)} />
      </label>
    </div>
  )
}

export function Segmented<T extends string>({
  options,
  value,
  onChange,
  label,
}: {
  options: { value: T; label: string }[]
  value: T
  onChange: (v: T) => void
  label: string
}) {
  return (
    <div className="segmented" role="radiogroup" aria-label={label}>
      {options.map((o) => (
        <button key={o.value} type="button" role="radio" aria-checked={o.value === value} onClick={() => onChange(o.value)}>
          {o.label}
        </button>
      ))}
    </div>
  )
}
