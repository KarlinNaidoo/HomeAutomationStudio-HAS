import { useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'

/** In-app text prompt, styled like ConfirmDialog (replaces window.prompt). */
export function PromptDialog({ title, label, initial = '', placeholder, confirmLabel = 'Save', onConfirm, onCancel }: {
  title: string
  label: string
  initial?: string
  placeholder?: string
  confirmLabel?: string
  onConfirm: (value: string) => void
  onCancel: () => void
}) {
  const [value, setValue] = useState(initial)
  const inputRef = useRef<HTMLInputElement>(null)
  const cancel = useRef(onCancel)
  cancel.current = onCancel
  useEffect(() => {
    inputRef.current?.focus()
    inputRef.current?.select()
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); cancel.current() } }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [])
  const ok = value.trim().length > 0
  const submit = () => { if (ok) onConfirm(value.trim()) }
  return createPortal(
    <div className="modal-backdrop confirm-backdrop" onClick={(e) => { e.stopPropagation(); onCancel() }}>
      <form className="modal glass confirm" role="dialog" aria-modal="true" aria-label={title} onClick={(e) => e.stopPropagation()}
        onSubmit={(e) => { e.preventDefault(); submit() }}>
        <div className="confirm-body">
          <h2>{title}</h2>
          <label className="field"><span>{label}</span>
            <input ref={inputRef} value={value} placeholder={placeholder} onChange={(e) => setValue(e.target.value)} />
          </label>
        </div>
        <div className="modal-foot">
          <span />
          <button type="button" className="btn ghost" onClick={onCancel}>Cancel</button>
          <button type="submit" className="btn primary" disabled={!ok}>{confirmLabel}</button>
        </div>
      </form>
    </div>,
    document.body,
  )
}
