import type { Trigger } from './types'

/** Monday first, as people read a week; values are JS weekdays (0 = Sunday). */
export const WEEK: { day: number; short: string; long: string }[] = [
  { day: 1, short: 'Mon', long: 'Monday' },
  { day: 2, short: 'Tue', long: 'Tuesday' },
  { day: 3, short: 'Wed', long: 'Wednesday' },
  { day: 4, short: 'Thu', long: 'Thursday' },
  { day: 5, short: 'Fri', long: 'Friday' },
  { day: 6, short: 'Sat', long: 'Saturday' },
  { day: 0, short: 'Sun', long: 'Sunday' },
]

export const WEEKDAYS = [1, 2, 3, 4, 5]
export const WEEKENDS = [0, 6]
export const MAX_DELAY_MS = 24 * 3_600_000
export const MAX_SUN_OFFSET_MIN = 720

export type TriggerType = 'device' | 'time' | 'sun'

export function triggerType(t: Trigger): TriggerType {
  if (t.sun) return 'sun'
  if (t.time !== undefined && t.time !== null) return 'time'
  return 'device'
}

/** Sorted, unique, 0-6 only; all seven days collapse to [] ("every day"). */
export function normaliseDays(days: number[] | undefined): number[] {
  const set = [...new Set((days ?? []).filter((d) => Number.isInteger(d) && d >= 0 && d <= 6))].sort((a, b) => a - b)
  return set.length === 7 ? [] : set
}

const same = (a: number[], b: number[]) => a.length === b.length && a.every((x, i) => x === b[i])

/** "Every day", "Every weekday", "Weekends", "Every Monday", "Mon, Wed and Fri". */
export function daysPhrase(days: number[] | undefined): string {
  const d = normaliseDays(days)
  if (d.length === 0) return 'Every day'
  if (same(d, WEEKDAYS)) return 'Every weekday'
  if (same(d, WEEKENDS)) return 'Weekends'
  const names = WEEK.filter((w) => d.includes(w.day))
  if (names.length === 1) return `Every ${names[0].long}`
  const shorts = names.map((w) => w.short)
  return `${shorts.slice(0, -1).join(', ')} and ${shorts[shorts.length - 1]}`
}

/** "HH:mm" in 24 h, or undefined. Accepts "4:00", "0400", "04.00" and tidies them. */
export function parseTime(text: string): string | undefined {
  const m = /^\s*(\d{1,2})\s*[:h.]?\s*(\d{2})\s*$/.exec(text)
  if (!m) return undefined
  const h = Number(m[1])
  const min = Number(m[2])
  if (h > 23 || min > 59) return undefined
  return `${String(h).padStart(2, '0')}:${String(min).padStart(2, '0')}`
}

/** "2 h", "1 h 30 min", "45 min", "90 s" style durations for sentences. */
export function formatDelay(ms: number): string {
  const s = Math.round(ms / 1000)
  if (s < 60 || s % 60 !== 0) return `${s}s`
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  if (h > 0 && m > 0) return `${h} h ${m} min`
  if (h > 0) return `${h} h`
  return `${m} min`
}

/** "Every weekday at 04:00", "Every day at sunset", "Weekends 30 min before sunrise". */
export function describeSchedule(t: Trigger): string {
  const days = daysPhrase(t.days)
  if (t.sun) {
    const off = Math.round(t.offsetMinutes ?? 0)
    if (off === 0) return `${days} at ${t.sun}`
    return `${days} ${formatDelay(Math.abs(off) * 60_000)} ${off < 0 ? 'before' : 'after'} ${t.sun}`
  }
  return `${days} at ${t.time}`
}

/** Units for a delay: the biggest that divides it exactly. */
export type DelayUnit = 's' | 'min' | 'h'
export const UNIT_MS: Record<DelayUnit, number> = { s: 1000, min: 60_000, h: 3_600_000 }

export function delayUnit(ms: number): DelayUnit {
  if (ms > 0 && ms % UNIT_MS.h === 0) return 'h'
  if (ms > 0 && ms % UNIT_MS.min === 0) return 'min'
  return 's'
}
