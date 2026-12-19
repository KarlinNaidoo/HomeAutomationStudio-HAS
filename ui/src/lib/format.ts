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
  const h = date.getHours()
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
 * Monthly estimate from daily totals: average over the days that actually have data
 * (not the length of the selected range), so 7- and 30-day views agree.
 */
export function monthlyEstimateKwh(days: [string, number][], daysPerMonth = 30): number {
  const withData = days.filter(([, kwh]) => kwh > 0)
  if (withData.length === 0) return 0
  return (withData.reduce((s, [, kwh]) => s + kwh, 0) / withData.length) * daysPerMonth
}
