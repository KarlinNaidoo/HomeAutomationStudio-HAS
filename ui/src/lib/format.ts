/** The one number format used across the app (en-ZA: decimal comma, space as thousands separator). */
export const LOCALE = 'en-ZA'

const formatters = new Map<string, Intl.NumberFormat>()

/** Formats a number in the app locale with between `minDigits` and `maxDigits` decimals. */
export function formatDecimal(v: number, maxDigits = 1, minDigits = 0): string {
  if (!Number.isFinite(v)) return '–'
  const key = `${minDigits}:${maxDigits}`
  let f = formatters.get(key)
  if (!f) {
    f = new Intl.NumberFormat(LOCALE, { minimumFractionDigits: minDigits, maximumFractionDigits: maxDigits })
    formatters.set(key, f)
  }
  // Avoid "-0".
  const out = f.format(v)
  return /^-0([,.]0*)?$/.test(out) ? out.slice(1) : out
}

export function formatNumber(v: number, digits = 1): string {
  if (!Number.isFinite(v)) return '–'
  if (Math.abs(v) >= 100) return formatDecimal(Math.round(v), 0)
  return formatDecimal(v, digits)
}

/** 3000 W -> "3,0 kW", 60 W -> "60 W". */
export function formatPower(w: number): string {
  if (Math.abs(w) >= 1000) return `${formatDecimal(w / 1000, 1, 1)} kW`
  return `${formatDecimal(Math.round(w), 0)} W`
}

export function formatMoney(amount: number, currency = 'ZAR'): string {
  try {
    return new Intl.NumberFormat(LOCALE, { style: 'currency', currency, maximumFractionDigits: 2 }).format(amount)
  } catch {
    return `${currency} ${formatDecimal(amount, 2, 2)}`
  }
}

/** kWh with sensible precision: 0,004 kWh, 2,35 kWh, 128 kWh. */
export function formatKwh(kwh: number): string {
  const a = Math.abs(kwh)
  if (a === 0) return '0 kWh'
  if (a < 0.1) return `${formatDecimal(kwh, 3, 3)} kWh`
  if (a < 100) return `${formatDecimal(kwh, 2, 2)} kWh`
  return `${formatDecimal(Math.round(kwh), 0)} kWh`
}

/** "1 device", "3 devices". */
export function plural(n: number, word: string, many = `${word}s`): string {
  return `${n} ${n === 1 ? word : many}`
}

export function timeAgo(iso: string, now = Date.now()): string {
  const s = Math.max(0, Math.round((now - new Date(iso).getTime()) / 1000))
  if (s < 10) return 'just now'
  if (s < 60) return `${s}s ago`
  if (s < 3600) return `${Math.floor(s / 60)} min ago`
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`
  return `${Math.floor(s / 86400)} d ago`
}

export function greeting(date = new Date()): string {
  const h = zonedParts(date).hour
  if (h < 5) return 'Good night'
  if (h < 12) return 'Good morning'
  if (h < 18) return 'Good afternoon'
  return 'Good evening'
}

export function slug(s: string): string {
  return (
    s
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-|-$/g, '') || 'item'
  )
}

/** `base`, then `base-2`, `base-3`... until the id is not taken. */
export function uniqueId(base: string, taken: Iterable<string>): string {
  const used = new Set(taken)
  if (!used.has(base)) return base
  for (let i = 2; ; i++) if (!used.has(`${base}-${i}`)) return `${base}-${i}`
}

/**
 * Monthly estimate from daily totals: average over the days present in the series (zero-use days included)
 * (not the length of the selected range), so 7- and 30-day views agree.
 */
export function monthlyEstimateKwh(days: [string, number][], daysPerMonth = 30): number {
  // A day in the series with zero use is still a day of data (the geyser was off), so count it.
  const withData = days.filter(([, kwh]) => Number.isFinite(kwh))
  if (withData.length === 0) return 0
  return (withData.reduce((s, [, kwh]) => s + kwh, 0) / withData.length) * daysPerMonth
}

// ---------------------------------------------------------------------------
// Dates and times: en-ZA, 24 h, in the hub's configured time zone (home settings).
// ---------------------------------------------------------------------------

let hubTimeZone: string | undefined

/** Uses the hub's time zone for every date and time shown. Unknown zones fall back to the browser's. */
export function setTimeZone(tz: string | undefined): void {
  const next = tz && isValidTimeZone(tz) ? tz : undefined
  if (next !== hubTimeZone) {
    hubTimeZone = next
    dateFormatters.clear()
  }
}

export function getTimeZone(): string | undefined {
  return hubTimeZone
}

export function isValidTimeZone(tz: string): boolean {
  try {
    new Intl.DateTimeFormat(LOCALE, { timeZone: tz })
    return true
  } catch {
    return false
  }
}

const dateFormatters = new Map<string, Intl.DateTimeFormat>()
function dtf(key: string, opts: Intl.DateTimeFormatOptions, utc = false): Intl.DateTimeFormat {
  const k = `${key}|${utc}`
  let f = dateFormatters.get(k)
  if (!f) {
    f = new Intl.DateTimeFormat(LOCALE, { ...opts, timeZone: utc ? 'UTC' : hubTimeZone })
    dateFormatters.set(k, f)
  }
  return f
}

type DateInput = string | number | Date
const toDate = (v: DateInput) => (v instanceof Date ? v : new Date(v))
/** "2026-12-19" is a calendar date, not an instant: format it as-is, whatever the zone. */
const isDateOnly = (v: DateInput) => typeof v === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(v)

function parts(f: Intl.DateTimeFormat, d: Date): Record<string, string> {
  const out: Record<string, string> = {}
  for (const p of f.formatToParts(d)) if (p.type !== 'literal') out[p.type] = p.value
  return out
}

/** Hour, minute and weekday (0 = Sunday) of an instant in the hub's time zone. */
export function zonedParts(v: DateInput): { year: number; month: number; day: number; hour: number; minute: number; second: number; weekday: number } {
  const p = parts(
    dtf('parts', { year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric', second: 'numeric', weekday: 'short', hourCycle: 'h23' }),
    toDate(v),
  )
  return {
    year: Number(p.year),
    month: Number(p.month),
    day: Number(p.day),
    hour: Number(p.hour) % 24,
    minute: Number(p.minute),
    second: Number(p.second),
    weekday: ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'].indexOf(p.weekday),
  }
}

/** Offset of the hub's zone from UTC at that instant, in ms (SAST: +7 200 000). */
export function zoneOffsetMs(t: number): number {
  const p = zonedParts(t)
  const asUtc = Date.UTC(p.year, p.month - 1, p.day, p.hour, p.minute, p.second)
  return asUtc - Math.floor(t / 1000) * 1000
}

/** "08:12" (or "08:12:05"). */
export function formatTime(v: DateInput, seconds = false): string {
  const d = toDate(v)
  if (Number.isNaN(d.getTime())) return '–'
  const p = parts(dtf(`time${seconds}`, { hour: '2-digit', minute: '2-digit', ...(seconds ? { second: '2-digit' } : {}), hourCycle: 'h23' }), d)
  return seconds ? `${p.hour}:${p.minute}:${p.second}` : `${p.hour}:${p.minute}`
}

/** "Sat 19 Dec". */
export function formatDay(v: DateInput): string {
  const d = toDate(v)
  if (Number.isNaN(d.getTime())) return '–'
  const p = parts(dtf('day', { weekday: 'short', day: 'numeric', month: 'short' }, isDateOnly(v)), d)
  return `${p.weekday} ${p.day} ${p.month}`
}

/** "Sat 19" (chart ticks). */
export function formatWeekdayDay(v: DateInput): string {
  const d = toDate(v)
  const p = parts(dtf('wdd', { weekday: 'short', day: 'numeric' }, isDateOnly(v)), d)
  return `${p.weekday} ${p.day}`
}

/** "Sat" for a calendar date or instant. */
export function formatWeekday(v: DateInput): string {
  return parts(dtf('wd', { weekday: 'short' }, isDateOnly(v)), toDate(v)).weekday
}

/** "19" for a calendar date or instant. */
export function formatDayOfMonth(v: DateInput): string {
  return parts(dtf('dom', { day: 'numeric' }, isDateOnly(v)), toDate(v)).day
}

/** "Saturday 19 December". */
export function formatLongDate(v: DateInput = new Date()): string {
  const p = parts(dtf('long', { weekday: 'long', day: 'numeric', month: 'long' }, isDateOnly(v)), toDate(v))
  return `${p.weekday} ${p.day} ${p.month}`
}

/** "Sat 19 Dec 08:12". */
export function formatDateTime(v: DateInput, seconds = false): string {
  return `${formatDay(v)} ${formatTime(v, seconds)}`
}

/** "08:12" today, else "Sat 19 Dec 08:12". */
export function formatWhen(v: DateInput, now: DateInput = new Date()): string {
  const a = zonedParts(v)
  const b = zonedParts(now)
  return a.year === b.year && a.month === b.month && a.day === b.day ? formatTime(v) : formatDateTime(v)
}

/** Temperatures always carry one decimal: 21 -> "21,0". */
export function formatTemperature(v: number): string {
  return formatDecimal(v, 1, 1)
}

/** Accepts "3,5" or "3.5" (and "1 234,5"): the en-ZA decimal comma or a point. NaN when it isn't a number. */
export function parseDecimal(text: string): number {
  const t = text.trim().replace(/[\s\u00a0\u202f]/g, '')
  if (!t) return NaN
  const normalised = t.includes(',') && !t.includes('.') ? t.replace(',', '.') : t.replace(/,/g, '')
  return /^-?\d*\.?\d+$|^-?\d+\.$/.test(normalised) ? Number(normalised) : NaN
}
