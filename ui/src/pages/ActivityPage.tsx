import type { HomeState } from '../lib/homeState'
import { activityText } from '../lib/homeState'
import { Icon } from '../lib/icons'
import { PageHeader } from '../components/Shell'

const kindIcon = { command: 'power', automation: 'flow', online: 'wifi', offline: 'alert', discovered: 'sparkle', error: 'alert' } as const

export function ActivityPage({ home, onOpen }: { home: HomeState; onOpen: (id: string) => void }) {
  return (
    <>
      <PageHeader title="Activity" subtitle="Everything that happened since you opened the app" />
      <ul className="timeline glass">
        {home.activity.length === 0 && <li className="muted pad">Nothing has happened yet.</li>}
        {home.activity.map((a) => (
          <li key={a.id} className={`event ${a.kind}`}>
            <span className="event-icon">
              <Icon name={kindIcon[a.kind]} size={16} />
            </span>
            {a.deviceId ? (
              <button type="button" className="link-btn" onClick={() => onOpen(a.deviceId!)}>
                {activityText(home, a)}
              </button>
            ) : (
              <span>{activityText(home, a)}</span>
            )}
            <time className="muted">{new Date(a.at).toLocaleTimeString()}</time>
          </li>
        ))}
      </ul>
    </>
  )
}
