import { useEffect, useState, type ReactNode } from 'react'
import { Icon } from '../lib/icons'
import type { LinkStatus } from '../lib/useHome'
import { Portal } from './Portal'

export type Page = 'home' | 'devices' | 'energy' | 'network' | 'automations' | 'activity' | 'settings'

const NAV: { page: Page; label: string; icon: string; primary?: boolean }[] = [
  { page: 'home', label: 'Home', icon: 'home', primary: true },
  { page: 'devices', label: 'Devices', icon: 'grid', primary: true },
  { page: 'energy', label: 'Energy', icon: 'bolt', primary: true },
  { page: 'network', label: 'Network', icon: 'wifi' },
  { page: 'automations', label: 'Automations', icon: 'flow', primary: true },
  { page: 'activity', label: 'Activity', icon: 'activity' },
  { page: 'settings', label: 'Settings', icon: 'settings' },
]

/** Pages that live behind "More" in the phone's bottom bar (which has room for five items). */
const MORE = NAV.filter((n) => !n.primary)

export function Shell({
  page,
  onNavigate,
  status,
  homeName,
  theme,
  onToggleTheme,
  badge,
  children,
}: {
  page: Page
  onNavigate: (p: Page) => void
  status: LinkStatus
  homeName: string
  theme: 'dark' | 'light'
  onToggleTheme: () => void
  badge?: Partial<Record<Page, number>>
  children: ReactNode
}) {
  const [moreOpen, setMoreOpen] = useState(false)
  const inMore = MORE.some((n) => n.page === page)
  useEffect(() => {
    if (!moreOpen) return
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && setMoreOpen(false)
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [moreOpen])
  const go = (p: Page) => {
    setMoreOpen(false)
    onNavigate(p)
  }

  return (
    <div className="shell">
      <div className="aurora" aria-hidden="true" />
      <nav className="sidebar glass" aria-label="Main">
        <div className="brand">
          <span className="brand-mark">
            <Icon name="sparkle" size={18} />
          </span>
          <span className="brand-name">{homeName}</span>
        </div>
        <ul>
          {NAV.map((n) => (
            <li key={n.page} className={n.primary ? undefined : 'nav-secondary'}>
              <button type="button" className={`nav-item${page === n.page ? ' current' : ''}`} aria-current={page === n.page ? 'page' : undefined} onClick={() => go(n.page)}>
                <Icon name={n.icon} />
                <span className="nav-label">{n.label}</span>
                {badge?.[n.page] ? <span className="badge-count">{badge[n.page]}</span> : null}
              </button>
            </li>
          ))}
          <li className="nav-more">
            <button
              type="button"
              className={`nav-item${inMore ? ' current' : ''}`}
              aria-haspopup="dialog"
              aria-expanded={moreOpen}
              onClick={() => setMoreOpen((o) => !o)}
            >
              <Icon name="more" />
              <span className="nav-label">More</span>
            </button>
          </li>
        </ul>
        <div className="sidebar-foot">
          <span className={`link-status ${status}`} role="status" aria-label="Connection">
            <i className="dot" />
            <span className="nav-label">{status === 'live' ? 'Live' : status === 'connecting' ? 'Connecting…' : 'Reconnecting…'}</span>
          </span>
          <button type="button" className="icon-btn" onClick={onToggleTheme} aria-label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}>
            <Icon name={theme === 'dark' ? 'sun' : 'moon'} />
          </button>
        </div>
      </nav>
      <main className="content">{children}</main>
      {moreOpen && (
        <Portal>
          <div className="sheet-backdrop" onClick={() => setMoreOpen(false)}>
            <div className="sheet glass" role="dialog" aria-modal="true" aria-label="More pages" onClick={(e) => e.stopPropagation()}>
              <ul>
                {MORE.map((n) => (
                  <li key={n.page}>
                    <button type="button" className={`sheet-item${page === n.page ? ' current' : ''}`} aria-current={page === n.page ? 'page' : undefined} onClick={() => go(n.page)}>
                      <Icon name={n.icon} />
                      {n.label}
                    </button>
                  </li>
                ))}
                <li>
                  <button type="button" className="sheet-item" onClick={onToggleTheme}>
                    <Icon name={theme === 'dark' ? 'sun' : 'moon'} />
                    {theme === 'dark' ? 'Light theme' : 'Dark theme'}
                  </button>
                </li>
              </ul>
              <p className="sheet-status muted">
                <span className={`link-status ${status}`}>
                  <i className="dot" />
                </span>{' '}
                {status === 'live' ? 'Connected to the hub' : status === 'connecting' ? 'Connecting…' : 'Reconnecting…'}
              </p>
            </div>
          </div>
        </Portal>
      )}
    </div>
  )
}

export function PageHeader({ title, subtitle, actions }: { title: string; subtitle?: ReactNode; actions?: ReactNode }) {
  return (
    <header className="page-header">
      <div>
        <h1>{title}</h1>
        {subtitle && <p className="muted">{subtitle}</p>}
      </div>
      {actions && <div className="page-actions">{actions}</div>}
    </header>
  )
}

export function StatTile({ label, value, sub, icon }: { label: string; value: ReactNode; sub?: ReactNode; icon: string }) {
  return (
    <div className="stat glass">
      <span className="stat-icon">
        <Icon name={icon} size={18} />
      </span>
      <span className="stat-label">{label}</span>
      <span className="stat-value">{value}</span>
      {sub && <span className="stat-sub">{sub}</span>}
    </div>
  )
}
