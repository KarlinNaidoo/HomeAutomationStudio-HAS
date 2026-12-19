import type { ReactNode } from 'react'
import { createPortal } from 'react-dom'

/**
 * Renders overlays (drawers, the automation editor, sheets) straight into <body>, so they sit above
 * the sidebar and bottom nav whatever stacking context the page content creates.
 */
export function Portal({ children }: { children: ReactNode }) {
  return typeof document === 'undefined' ? <>{children}</> : createPortal(children, document.body)
}
