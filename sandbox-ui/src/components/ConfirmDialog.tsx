import { useEffect, useRef, type ReactNode } from 'react'
import { createPortal } from 'react-dom'

/** In-app confirm, styled like the rest of the glass UI (replaces window.confirm). */
export function ConfirmDialog({ title, children, confirmLabel = 'Confirm', cancelLabel = 'Cancel', danger, extra, onConfirm, onCancel }: {
  title: string
  children?: ReactNode
  confirmLabel?: string
  cancelLabel?: string
  danger?: boolean
  extra?: ReactNode
  onConfirm: () => void
  onCancel: () => void
}) {
  const cancelRef = useRef<HTMLButtonElement>(null)
  const cancel = useRef(onCancel)
  cancel.current = onCancel
  useEffect(() => {
    cancelRef.current?.focus()
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); cancel.current() } }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [])
  // Rendered into <body>: glass panels use backdrop-filter, which would trap position: fixed inside them.
  return createPortal(
    <div className="modal-backdrop confirm-backdrop" onClick={(e) => { e.stopPropagation(); onCancel() }}>
      <div className="modal glass confirm" role="alertdialog" aria-modal="true" aria-label={title} onClick={(e) => e.stopPropagation()}>
        <div className="confirm-body">
          <h2>{title}</h2>
          {children}
        </div>
        <div className="modal-foot">
          {extra ?? <span />}
          <button ref={cancelRef} className="btn ghost" onClick={onCancel}>{cancelLabel}</button>
          <button className={`btn ${danger ? 'danger-solid' : 'primary'}`} onClick={onConfirm}>{confirmLabel}</button>
        </div>
      </div>
    </div>,
    document.body,
  )
}
