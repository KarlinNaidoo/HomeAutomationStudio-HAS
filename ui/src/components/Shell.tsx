import type { ReactNode } from 'react'
import { Icon } from '../lib/icons'
import type { LinkStatus } from '../lib/useHome'

export type Page = 'home' | 'devices' | 'energy' | 'network' | 'automations' | 'activity' | 'settings'

const NAV: { page: Page; label: string; icon: string }[] = [
  { page: 'home', label: 'Home', icon: 'home' },
  { page: 'devices', label: 'Devices', icon: 'grid' },
  { page: 'energy', label: 'Energy', icon: 'bolt' },
  { page: 'network', label: 'Network', icon: 'wifi' },
  { page: 'automations', label: 'Automations', icon: 'flow' },
  { page: 'activity', label: 'Activity', icon: 'activity' },
  { page: 'settings', label: 'Settings', icon: 'settings' },
]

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
  return (
    <div className="shell">
      <div className="aurora" aria-hidden="true">
        <span className="blob b1" />
        <span className="blob b2" />
        <span className="blob b3" />
      </div>
      <nav className="sidebar glass" aria-label="Main">
        <div className="brand">
          <span className="brand-mark">
            <Icon name="sparkle" size={18} />
          </span>
          <span className="brand-name">{homeName}</span>
        </div>
        <ul>
          {NAV.map((n) => (
            <li key={n.page}>
              <button type="button" className={`nav-item${page === n.page ? ' current' : ''}`} aria-current={page === n.page ? 'page' : undefined} onClick={() => onNavigate(n.page)}>
                <Icon name={n.icon} />
                <span className="nav-label">{n.label}</span>
                {badge?.[n.page] ? <span className="badge-count">{badge[n.page]}</span> : null}
              </button>
            </li>
          ))}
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
