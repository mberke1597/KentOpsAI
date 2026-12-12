import { formatNumber } from '../charts/format'
import { isDemo } from '../demo/mode'

export { formatNumber }

/** 99.62 -> "%99,62" */
/** Token counts in a readable unit: 812, 4,2 bin, 1,35 milyon. */
export const formatTokens = (n: number) =>
  n >= 1_000_000 ? `${formatNumber(n / 1_000_000, 2)} milyon` : n >= 1000 ? `${formatNumber(n / 1000, 1)} bin` : formatNumber(n, 0)

/** Availability for display: a missing value is "Veri yok", never 0. */
export const formatAvailability = (value: number | null) => (value === null ? 'Veri yok' : formatPercent(value))

export const formatPercent = (value: number, decimals = 2) => `%${formatNumber(value, decimals)}`

const dateTime = new Intl.DateTimeFormat('tr-TR', {
  day: 'numeric',
  month: 'long',
  year: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  timeZone: 'Europe/Istanbul',
})

/** "12 Aralık 2026, 14.30" */
export const formatDateTime = (iso: string) => dateTime.format(new Date(iso))

/** Whole minutes between two ISO timestamps (never negative). */
export const minutesBetween = (fromIso: string, toIso: string) =>
  Math.max(0, Math.round((Date.parse(toIso) - Date.parse(fromIso)) / 60_000))

/** ISO week number of a date. */
function isoWeek(date: Date): number {
  const d = new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate()))
  d.setUTCDate(d.getUTCDate() + 4 - (d.getUTCDay() || 7))
  const yearStart = Date.UTC(d.getUTCFullYear(), 0, 1)
  return Math.ceil(((d.getTime() - yearStart) / 86_400_000 + 1) / 7)
}

/** ["43. hafta", ..., "Bu hafta"] from Monday dates; the last entry is the current week. */
export function weekLabels(weekStarts: string[], short = false): string[] {
  // Presentation mode buckets are hours of today, not weeks.
  if (isDemo) return weekStarts.map((start, i) => (i === weekStarts.length - 1 ? 'Şimdi' : hourLabel(start)))
  return weekStarts.map((start, i) =>
    i === weekStarts.length - 1 ? 'Bu hafta' : `${isoWeek(new Date(start))}. ${short ? 'hf' : 'hafta'}`,
  )
}

const hourFormat = new Intl.DateTimeFormat('tr-TR', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: 'Europe/Istanbul' })

/** "15:00" in Istanbul time for an ISO timestamp. */
export const hourLabel = (iso: string) => hourFormat.format(new Date(iso))
