import { useEffect, useState } from 'react'
import { api } from '../lib/api'
import { slug } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { Icon, roomIcons } from '../lib/icons'
import type { HomeSettings } from '../lib/types'
import { PageHeader } from '../components/Shell'

export function SettingsPage({ home }: { home: HomeState }) {
  const [settings, setSettings] = useState<HomeSettings>(home.config.settings)
  const [saved, setSaved] = useState(false)
  const [newRoom, setNewRoom] = useState('')
  const [error, setError] = useState<string>()
  useEffect(() => setSettings(home.config.settings), [home.config.settings])

  const saveSettings = async (e: React.FormEvent) => {
    e.preventDefault()
    try {
      await api.saveSettings(settings)
      setSaved(true)
      setTimeout(() => setSaved(false), 2000)
    } catch (err) {
      setError((err as Error).message)
    }
  }

  const addRoom = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!newRoom.trim()) return
    let id = slug(newRoom)
    if (home.config.rooms.some((r) => r.id === id)) id = `${id}-${home.config.rooms.length}`
    await api.saveRoom({ id, name: newRoom.trim(), icon: 'home', order: home.config.rooms.length })
    setNewRoom('')
  }

  const deviceCount = (roomId: string) => Object.values(home.config.devices).filter((d) => d.roomId === roomId).length

  return (
    <>
      <PageHeader title="Settings" />
      <div className="grid-2">
        <form className="panel glass" onSubmit={saveSettings} aria-label="Home settings">
          <h2>Home</h2>
          <label className="field">
            <span>Home name</span>
            <input value={settings.homeName} onChange={(e) => setSettings({ ...settings, homeName: e.target.value })} />
          </label>
          <label className="field">
            <span>Electricity price per kWh ({settings.currency})</span>
            <input
              type="number"
              step="0.01"
              min={0}
              value={settings.tariffPerKwh}
              onChange={(e) => setSettings({ ...settings, tariffPerKwh: Number(e.target.value) })}
            />
          </label>
          <label className="field">
            <span>Time zone</span>
            <input value={settings.timeZone} onChange={(e) => setSettings({ ...settings, timeZone: e.target.value })} />
          </label>
          {error && <p className="banner warn">{error}</p>}
          <button type="submit" className="btn primary">
            {saved ? 'Saved' : 'Save'}
          </button>
        </form>

        <section className="panel glass" aria-label="Rooms">
          <h2>Rooms</h2>
          <ul className="room-list">
            {home.config.rooms.map((r) => (
              <li key={r.id} className="glass-inset">
                <div className="icon-pick" role="radiogroup" aria-label={`Icon for ${r.name}`}>
                  {roomIcons.map((i) => (
                    <button
                      key={i}
                      type="button"
                      role="radio"
                      aria-checked={r.icon === i}
                      aria-label={i}
                      className={r.icon === i ? 'on' : ''}
                      onClick={() => api.saveRoom({ ...r, icon: i })}
                    >
                      <Icon name={i} size={16} />
                    </button>
                  ))}
                </div>
                <input
                  aria-label={`Name of ${r.name}`}
                  defaultValue={r.name}
                  onBlur={(e) => e.target.value.trim() && e.target.value !== r.name && api.saveRoom({ ...r, name: e.target.value })}
                />
                <span className="muted">{deviceCount(r.id)} devices</span>
                <button type="button" className="icon-btn" aria-label={`Delete ${r.name}`} onClick={() => api.deleteRoom(r.id)}>
                  <Icon name="trash" size={16} />
                </button>
              </li>
            ))}
          </ul>
          <form className="row-form" onSubmit={addRoom}>
            <input aria-label="New room name" placeholder="Add a room, e.g. Study" value={newRoom} onChange={(e) => setNewRoom(e.target.value)} />
            <button type="submit" className="btn">
              <Icon name="plus" size={16} /> Add
            </button>
          </form>
        </section>
      </div>
    </>
  )
}
