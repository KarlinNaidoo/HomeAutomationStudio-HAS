import { signalBars, signalWord } from '../lib/devices'

/** Four Wi-Fi bars plus the dBm value, e.g. "▂▄▆_ -64 dBm". */
export function SignalBars({ dbm, showValue = true }: { dbm?: number; showValue?: boolean }) {
  if (dbm === undefined) return <span className="muted">–</span>
  const bars = signalBars(dbm)
  return (
    <span className={`signal s${bars}`} role="img" aria-label={`Wi-Fi ${signalWord(dbm)}, ${Math.round(dbm)} dBm`} title={signalWord(dbm)}>
      <span className="bars" aria-hidden="true">
        {[1, 2, 3, 4].map((n) => (
          <i key={n} className={n <= bars ? 'on' : ''} style={{ height: 3 + n * 3 }} />
        ))}
      </span>
      {showValue && <span className="signal-value">{Math.round(dbm)} dBm</span>}
    </span>
  )
}
