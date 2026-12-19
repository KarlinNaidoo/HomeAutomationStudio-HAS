import { useState, type ReactNode } from 'react'

/**
 * A destructive button that asks first: the first press swaps it for "Confirm / Cancel" in place,
 * so nothing is deleted by a stray tap.
 */
export function ConfirmButton({
  children,
  label,
  question,
  confirmLabel,
  onConfirm,
  onAsk,
  detail,
  className = 'btn ghost danger',
}: {
  children: ReactNode
  /** Accessible name of the first button, e.g. "Delete Kitchen". */
  label: string
  /** e.g. "Delete the Kitchen room?" */
  question: string
  confirmLabel: string
  onConfirm: () => void | Promise<unknown>
  /** Called when the question is shown (e.g. to look up what else would be affected). */
  onAsk?: () => void
  /** Extra warning under the question. */
  detail?: ReactNode
  className?: string
}) {
  const [asking, setAsking] = useState(false)
  const [busy, setBusy] = useState(false)
  if (!asking) {
    return (
      <button type="button" className={className} aria-label={label} onClick={() => {
          setAsking(true)
          onAsk?.()
        }}>
        {children}
      </button>
    )
  }
  return (
    <span className="confirm" role="group" aria-label={question}>
      <span className="confirm-q">{question}</span>
      {detail && <span className="confirm-detail">{detail}</span>}
      <button type="button" className="btn small ghost" onClick={() => setAsking(false)} disabled={busy}>
        Cancel
      </button>
      <button
        type="button"
        className="btn small danger-solid"
        disabled={busy}
        onClick={async () => {
          setBusy(true)
          try {
            await onConfirm()
          } finally {
            setBusy(false)
            setAsking(false)
          }
        }}
      >
        {confirmLabel}
      </button>
    </span>
  )
}
