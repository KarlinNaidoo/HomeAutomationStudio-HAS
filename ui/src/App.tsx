import { useMemo, useState } from 'react'
import { api } from './lib/api'
import type { HomeState } from './lib/homeState'
import type { StateValue } from './lib/types'
import { useHome, type LinkStatus } from './lib/useHome'
import { DeviceCard } from './components/DeviceCard'
import { AutomationsView } from './components/AutomationsView'

type Tab = 'devices' | 'automations' | 'activity'

export default function App() {
  const { home, status } = useHome()
  return <HomeView home={home} status={status} onCommand={sendCommand} />
}

function sendCommand(deviceId: string, capabilityId: string, value: StateValue) {
  return api.sendCommand(deviceId, capabilityId, value).catch((e) => console.warn('command failed', e))
}

export function HomeView({
  home,
  status,
  onCommand,
}: {
  home: HomeState
  status: LinkStatus
  onCommand: (deviceId: string, capabilityId: string, value: StateValue) => unknown
}) {
  const [tab, setTab] = useState<Tab>('devices')
  const devices = useMemo(
    () => Object.values(home.devices).sort((a, b) => a.descriptor.name.localeCompare(b.descriptor.name)),
    [home.devices],
  )
  const offline = devices.filter((d) => !d.online).length

  return (
    <div className="app">
      <header className="topbar">
        <h1>Home Automation Studio</h1>
        <span className={`link ${status}`} role="status" aria-label="Connection">
          {status === 'live' ? 'Live' : status === 'connecting' ? 'Connecting…' : 'Reconnecting…'}
        </span>
      </header>
      <nav className="tabs" role="tablist">
        {(['devices', 'automations', 'activity'] as Tab[]).map((t) => (
          <button key={t} role="tab" aria-selected={tab === t} onClick={() => setTab(t)}>
            {t[0].toUpperCase() + t.slice(1)}
          </button>
        ))}
      </nav>
      <main>
        {tab === 'devices' && (
          <>
            <p className="muted summary">
              {devices.length} devices{offline ? `, ${offline} offline` : ''}
            </p>
            {devices.length === 0 ? (
              <p className="empty">No devices yet. Power on an ESPHome or Tasmota device pointed at this hub’s MQTT broker and it will appear here.</p>
            ) : (
              <div className="grid">
                {devices.map((d) => (
                  <DeviceCard key={d.descriptor.id} device={d} onCommand={onCommand} />
                ))}
              </div>
            )}
          </>
        )}
        {tab === 'automations' && <AutomationsView devices={devices} />}
        {tab === 'activity' && (
          <ul className="activity">
            {home.activity.length === 0 ? <li className="muted">Nothing has happened yet.</li> : null}
            {home.activity.map((a, i) => (
              <li key={i} className={a.ok ? '' : 'bad'}>
                <time>{new Date(a.at).toLocaleTimeString()}</time> {a.text}
              </li>
            ))}
          </ul>
        )}
      </main>
    </div>
  )
}
