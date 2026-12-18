import { useEffect, useState } from 'react'
import type { HomeState } from './lib/homeState'
import type { StateValue } from './lib/types'
import { useHome, type LinkStatus } from './lib/useHome'
import { Shell, type Page } from './components/Shell'
import { DeviceDrawer } from './components/DeviceDrawer'
import { HomePage } from './pages/HomePage'
import { DevicesPage } from './pages/DevicesPage'
import { EnergyPage } from './pages/EnergyPage'
import { AutomationsPage } from './pages/AutomationsPage'
import { ActivityPage } from './pages/ActivityPage'
import { SettingsPage } from './pages/SettingsPage'
import { NetworkPage } from './pages/NetworkPage'

const PAGES: Page[] = ['home', 'devices', 'energy', 'network', 'automations', 'activity', 'settings']

export default function App() {
  const { home, status, command } = useHome()
  return <HomeView home={home} status={status} onCommand={(d, c, v) => void command(d, c, v).catch(() => {})} />
}

function pageFromHash(): Page {
  const h = window.location.hash.replace('#/', '') as Page
  return PAGES.includes(h) ? h : 'home'
}

export function HomeView({ home, status, onCommand }: { home: HomeState; status: LinkStatus; onCommand: (deviceId: string, capabilityId: string, value: StateValue) => void }) {
  const [page, setPage] = useState<Page>(pageFromHash)
  const [openId, setOpenId] = useState<string | null>(null)
  const [theme, setTheme] = useState<'dark' | 'light'>(() => (localStorage.getItem('has-theme') as 'dark' | 'light') ?? 'dark')

  useEffect(() => {
    document.documentElement.dataset.theme = theme
    localStorage.setItem('has-theme', theme)
  }, [theme])
  useEffect(() => {
    const onHash = () => setPage(pageFromHash())
    window.addEventListener('hashchange', onHash)
    return () => window.removeEventListener('hashchange', onHash)
  }, [])

  const navigate = (p: Page) => {
    window.location.hash = `#/${p}`
    setPage(p)
  }
  const newCount = Object.keys(home.devices).filter((id) => !home.config.devices[id]?.adopted).length
  const open = openId ? home.devices[openId] : undefined

  return (
    <Shell
      page={page}
      onNavigate={navigate}
      status={status}
      homeName={home.config.settings.homeName}
      theme={theme}
      onToggleTheme={() => setTheme((t) => (t === 'dark' ? 'light' : 'dark'))}
      badge={{ home: newCount }}
    >
      {page === 'home' && <HomePage home={home} status={status} onOpen={setOpenId} onCommand={onCommand} />}
      {page === 'devices' && <DevicesPage home={home} onOpen={setOpenId} />}
      {page === 'energy' && <EnergyPage home={home} onOpen={setOpenId} />}
      {page === 'network' && <NetworkPage home={home} onOpen={setOpenId} />}
      {page === 'automations' && <AutomationsPage home={home} />}
      {page === 'activity' && <ActivityPage home={home} onOpen={setOpenId} />}
      {page === 'settings' && <SettingsPage home={home} />}
      {open && <DeviceDrawer home={home} device={open} onClose={() => setOpenId(null)} onCommand={onCommand} />}
    </Shell>
  )
}
