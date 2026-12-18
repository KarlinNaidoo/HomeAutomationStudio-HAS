export function formatNumber(v: number, digits = 1): string {
  if (!Number.isFinite(v)) return '–'
  if (Math.abs(v) >= 1000) return Math.round(v).toLocaleString('en-ZA')
  if (Math.abs(v) >= 100) return Math.round(v).toString()
  const f = 10 ** digits
  return (Math.round(v * f) / f).toString()
}

/** 3000 W -> "3.0 kW", 60 W -> "60 W". */
export function formatPower(w: number): string {
  if (Math.abs(w) >= 1000) return `${(w / 1000).toFixed(1)} kW`
  return `${Math.round(w)} W`
}

export function formatMoney(amount: number, currency = 'ZAR'): string {
  try {
    return new Intl.NumberFormat('en-ZA', { style: 'currency', currency, maximumFractionDigits: 2 }).format(amount)
  } catch {
    return `${currency} ${amount.toFixed(2)}`
  }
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

/** kWh with sensible precision: 0.004 kWh, 2.35 kWh, 128 kWh. */
export function formatKwh(kwh: number): string {
  const a = Math.abs(kwh)
  if (a === 0) return '0 kWh'
  if (a < 0.1) return `${kwh.toFixed(3)} kWh`
  if (a < 100) return `${kwh.toFixed(2)} kWh`
  return `${Math.round(kwh).toLocaleString('en-ZA')} kWh`
}
