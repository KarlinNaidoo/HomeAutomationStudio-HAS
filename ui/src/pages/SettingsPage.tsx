import { useEffect, useState } from 'react'
import { api } from '../lib/api'
import { formatDecimal, isValidTimeZone, parseDecimal, plural } from '../lib/format'
import type { HomeState } from '../lib/homeState'
import { Icon, roomIconNames, roomIcons } from '../lib/icons'
import type { HomeSettings } from '../lib/types'
import { PageHeader } from '../components/Shell'
import { ConfirmButton } from '../components/ConfirmButton'
import { MAX_ROOM_NAME, newRoomPlacement, roomNameProblem } from '../lib/rooms'

export function SettingsPage({ home }: { home: HomeState }) {
  const [settings, setSettings] = useState<HomeSettings>(home.config.settings)
  const [saved, setSaved] = useState(false)
  const [newRoom, setNewRoom] = useState('')
  const [error, setError] = useState<string>()
  const [roomError, setRoomError] = useState<string>()
  const [adding, setAdding] = useState(false)
  // Typed text for number fields, so "3,5" (decimal comma) or "3.5" both work while typing.
  const [tariffText, setTariffText] = useState(formatDecimal(home.config.settings.tariffPerKwh, 4, 2))
  const [latText, setLatText] = useState(coord(home.config.settings.latitude))
  const [lonText, setLonText] = useState(coord(home.config.settings.longitude))
  useEffect(() => {
    setSettings(home.config.settings)
    setTariffText(formatDecimal(home.config.settings.tariffPerKwh, 4, 2))
    setLatText(coord(home.config.settings.latitude))
    setLonText(coord(home.config.settings.longitude))
  }, [home.config.settings])

  const saveSettings = async (e: React.FormEvent) => {
    e.preventDefault()
    const tariff = parseDecimal(tariffText)
    if (!Number.isFinite(tariff) || tariff < 0) return setError('Enter the electricity price as a number, for example 3,50.')
    if (!isValidTimeZone(settings.timeZone.trim())) return setError(`“${settings.timeZone}” isn’t a time zone this browser knows. Try Africa/Johannesburg.`)
    const lat = latText.trim() ? parseDecimal(latText) : null
    const lon = lonText.trim() ? parseDecimal(lonText) : null
    if (lat !== null && !(Math.abs(lat) <= 90)) return setError('Latitude must be between -90 and 90.')
    if (lon !== null && !(Math.abs(lon) <= 180)) return setError('Longitude must be between -180 and 180.')
    if ((lat === null) !== (lon === null)) return setError('Enter both latitude and longitude, or neither.')
    try {
      // Both fields emptied: ask the hub to forget the location (null alone means "leave unchanged").
      const hadLocation = home.config.settings.latitude != null || home.config.settings.longitude != null
      const clearLocation = lat === null && lon === null && hadLocation
      await api.saveSettings({
        ...settings,
        timeZone: settings.timeZone.trim(),
        tariffPerKwh: tariff,
        latitude: lat,
        longitude: lon,
        ...(clearLocation ? { clearLocation: true } : {}),
      })
      setError(undefined)
      setSaved(true)
      setTimeout(() => setSaved(false), 2000)
    } catch (err) {
      setError((err as Error).message)
    }
  }

  const addRoom = async (e: React.FormEvent) => {
    e.preventDefault()
    const name = newRoom.trim()
    if (!name) return
    const problem = roomNameProblem(home.config.rooms, name)
    if (problem) return setRoomError(problem)
    const { id, order } = newRoomPlacement(home.config.rooms, name)
    setAdding(true)
    try {
      await api.saveRoom({ id, name, icon: 'home', order })
      setNewRoom('')
      setRoomError(undefined)
    } catch (err) {
      setRoomError(`Couldn’t add “${name}”: ${(err as Error).message}`)
    } finally {
      setAdding(false)
    }
  }

  /** Runs a room change and shows any failure under the list. */
  const roomChange = (p: Promise<unknown>) =>
    p.then(() => setRoomError(undefined)).catch((err: Error) => setRoomError(err.message))

  // Emptying both location fields clears the location: sunrise/sunset automations then stop running.
  const hadLocation = home.config.settings.latitude != null && home.config.settings.longitude != null
  const clearingLocation = hadLocation && !latText.trim() && !lonText.trim()
  const sunRules = (home.automations ?? []).filter((r) => r.trigger.sun)

  const deviceCount = (roomId: string) => Object.values(home.config.devices).filter((d) => d.roomId === roomId).length

  return (
    <>
      <PageHeader title="Settings" />
      <div className="grid-2">
        <form className="panel glass" onSubmit={saveSettings} aria-label="Home settings">
          <h2>Home</h2>
          <div className="field">
            <label htmlFor="settings-home-name">Home name</label>
            <input id="settings-home-name" value={settings.homeName} maxLength={60} onChange={(e) => setSettings({ ...settings, homeName: e.target.value })} />
          </div>
          <div className="field">
            <label htmlFor="settings-tariff">Electricity price per kWh ({settings.currency})</label>
            <input id="settings-tariff" inputMode="decimal" placeholder="3,50" value={tariffText} onChange={(e) => setTariffText(e.target.value)} />
          </div>
          <div className="field">
            <label htmlFor="settings-tz">Time zone</label>
            <input id="settings-tz" placeholder="Africa/Johannesburg" value={settings.timeZone} onChange={(e) => setSettings({ ...settings, timeZone: e.target.value })} />
          </div>
          <fieldset className="field coords">
            <legend>Location, for sunrise and sunset automations (optional)</legend>
            <label htmlFor="settings-lat">Latitude</label>
            <input id="settings-lat" inputMode="decimal" placeholder="-26,2" value={latText} onChange={(e) => setLatText(e.target.value)} />
            <label htmlFor="settings-lon">Longitude</label>
            <input id="settings-lon" inputMode="decimal" placeholder="28,0" value={lonText} onChange={(e) => setLonText(e.target.value)} />
          </fieldset>
          {clearingLocation && sunRules.length > 0 && (
            <p className="banner warn" role="status">
              {sunRules.length === 1 ? `“${sunRules[0].name || sunRules[0].id}” uses` : `${sunRules.length} automations use`} sunrise or sunset. Without a location{' '}
              {sunRules.length === 1 ? 'it stops' : 'they stop'} running until you add one again.
            </p>
          )}
          {error && (
            <p className="banner warn" role="alert">
              {error}
            </p>
          )}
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
                      aria-label={roomIconNames[i]}
                      title={roomIconNames[i]}
                      className={r.icon === i ? 'on' : ''}
                      onClick={() => roomChange(api.saveRoom({ ...r, icon: i }))}
                    >
                      <Icon name={i} size={16} />
                    </button>
                  ))}
                </div>
                <input
                  aria-label={`Name of ${r.name}`}
                  defaultValue={r.name}
                  maxLength={MAX_ROOM_NAME}
                  onBlur={(e) => {
                    const name = e.target.value.trim()
                    if (!name || name === r.name) {
                      e.target.value = r.name
                      return
                    }
                    const problem = roomNameProblem(home.config.rooms, name, r.id)
                    if (problem) {
                      setRoomError(problem)
                      e.target.value = r.name
                      return
                    }
                    roomChange(api.saveRoom({ ...r, name }))
                  }}
                />
                <span className="muted">{plural(deviceCount(r.id), 'device')}</span>
                <ConfirmButton
                  className="icon-btn"
                  label={`Delete ${r.name}`}
                  question={deviceCount(r.id) > 0 ? `Delete ${r.name}? Its ${plural(deviceCount(r.id), 'device')} will be unplaced.` : `Delete ${r.name}?`}
                  confirmLabel="Delete"
                  onConfirm={() => roomChange(api.deleteRoom(r.id))}
                >
                  <Icon name="trash" size={16} />
                </ConfirmButton>
              </li>
            ))}
          </ul>
          {roomError && (
            <p className="banner warn" role="alert">
              {roomError}
            </p>
          )}
          <form className="row-form" onSubmit={addRoom}>
            <input aria-label="New room name" maxLength={MAX_ROOM_NAME} placeholder="Add a room, e.g. Study" value={newRoom} onChange={(e) => setNewRoom(e.target.value)} />
            <button type="submit" className="btn" disabled={adding}>
              <Icon name="plus" size={16} /> Add
            </button>
          </form>
        </section>
      </div>
    </>
  )
}

const coord = (v: number | null | undefined) => (v === null || v === undefined ? '' : formatDecimal(v, 5))
