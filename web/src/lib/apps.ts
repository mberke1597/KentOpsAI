import type {
  IncidentSummary,
  ServiceOverview,
  ServiceStatus,
  UpState,
} from '../api/types'

export type AppId = 'ispark' | 'istanbulkart' | 'metro' | 'trafik'

// The dashboard's "applications" (İSPARK, İstanbulkart, ...) are a UI grouping of services:
// BFF contract v1 has services and teams but no application entity, so the grouping is derived
// from the OTel service-name prefix (the same convention as contracts/topology.yaml and loggen).
export const appConfig: Record<AppId, { name: string; initial: string; prefix: string }> = {
  ispark: { name: 'İSPARK', initial: 'İ', prefix: 'ispark-' },
  istanbulkart: { name: 'İstanbulkart', initial: 'K', prefix: 'istanbulkart-' },
  metro: { name: 'Metro İstanbul', initial: 'M', prefix: 'metro-' },
  trafik: { name: 'Trafik (TKM)', initial: 'T', prefix: 'tkm-' },
}

export const appIds = Object.keys(appConfig) as AppId[]

export const isAppId = (value: string | undefined): value is AppId =>
  value !== undefined && value in appConfig

/** Which app a service (OTel service.name such as ispark-park-service) belongs to. */
export function appOfService(service: string): AppId | undefined {
  return appIds.find((id) => service.startsWith(appConfig[id].prefix))
}

/** The apps an incident touches, in service order, without duplicates. */
export function appsOfIncident(incident: Pick<IncidentSummary, 'services'>): AppId[] {
  const ids = incident.services.map(appOfService).filter((id): id is AppId => Boolean(id))
  return [...new Set(ids)]
}

/** One application as the dashboard shows it, aggregated from its services. */
export type AppView = {
  id: AppId
  name: string
  initial: string
  team: string
  /** Display group such as "Java", ".NET (C#)", "Go". */
  language: string
  health: ServiceStatus
  upState: UpState
  /** Lowest 30-day availability of the app's services; null when none of them has data. */
  availability30d: number | null
  errorRatePct: number
  p95Seconds: number
  openIncidents: number
  mttrMinutes: number | null
  usersAffected: number
  lastCheckSecondsAgo: number
  availabilitySeries30d: number[]
  errorRateSeries24h: number[]
  latencySeries24h: number[]
  /** Timestamp of the last hourly point. */
  seriesEndsAt: string
  seriesTimestamps: string[]
  dependsOn: AppId[]
  usedBy: AppId[]
  services: ServiceOverview[]
}

const languageNames: Record<string, string> = {
  java: 'Java',
  dotnet: '.NET (C#)',
  go: 'Go',
  python: 'Python',
  nodejs: 'Node.js',
  node: 'Node.js',
}
// Not application runtimes: databases, caches, CI/CD.
const infraLanguages = new Set(['postgresql', 'postgres', 'redis', 'c', 'argo'])
const langOrder = ['Java', '.NET (C#)', 'Go', 'Python', 'Node.js']

const statusRank: Record<ServiceStatus, number> = { ok: 0, warn: 1, bad: 2 }
const upRank: Record<Exclude<UpState, 'unknown'>, number> = { up: 0, partial: 1, down: 2 }

const worst = <T extends string>(values: T[], rank: Record<T, number>, fallback: T): T =>
  values.reduce((a, b) => (rank[b] > rank[a] ? b : a), fallback)

/** Worst known up state; services without data (`unknown`) do not count, and an app with no data at all is `unknown`. */
const worstUp = (states: UpState[]): UpState => {
  const known = states.filter((s): s is Exclude<UpState, 'unknown'> => s !== 'unknown')
  return known.length ? worst(known, upRank, 'up') : 'unknown'
}

/** Most common application language of the app's services (ties: first listed). */
export function primaryLanguage(services: ServiceOverview[]): string {
  const counts = new Map<string, number>()
  for (const s of services) {
    const lang = s.language?.toLowerCase()
    if (!lang || infraLanguages.has(lang)) continue
    counts.set(lang, (counts.get(lang) ?? 0) + 1)
  }
  let best = ''
  let bestCount = 0
  for (const [lang, count] of counts) {
    if (count > bestCount) {
      best = lang
      bestCount = count
    }
  }
  return languageNames[best] ?? best
}

/** Merges keyed series (key = ISO timestamp or date, sorted ascending) of several services; a key present in some series is aggregated over those. */
export function mergeSeries(
  series: (readonly (readonly [string, number])[])[],
  pick: (...values: number[]) => number,
): [string, number][] {
  const byKey = new Map<string, number[]>()
  for (const s of series) {
    for (const [key, value] of s) byKey.set(key, [...(byKey.get(key) ?? []), value])
  }
  return [...byKey.entries()].sort(([a], [b]) => a.localeCompare(b)).map(([key, values]) => [key, pick(...values)])
}

/** Aggregates services into apps: worst status, lowest availability, highest error rate and latency. */
export function buildApps(services: ServiceOverview[], asOf: string): AppView[] {
  const asOfMs = Date.parse(asOf)
  return appIds.flatMap((id) => {
    const own = services.filter((s) => appOfService(s.id) === id)
    if (own.length === 0) return []
    const first = own[0]!
    // Services have different amounts of history (and databases have none): merge the series by timestamp / date.
    const daily = mergeSeries(own.map((s) => s.availability.daily.map((d) => [d.date, d.value] as const)), Math.min)
    const errors = mergeSeries(own.map((s) => s.errorRate.hourly.map((p) => [p.ts, p.value] as const)), Math.max)
    const latency = mergeSeries(own.map((s) => s.latencyP95.hourly.map((p) => [p.ts, p.value] as const)), Math.max)
    const availabilities = own.map((s) => s.availability.percent30d).filter((v): v is number => typeof v === 'number')
    const mttrs = own.map((s) => s.mttrMinutes).filter((m): m is number => typeof m === 'number')
    const external = (refs: { id: string }[]) =>
      refs.map((r) => appOfService(r.id)).filter((a): a is AppId => Boolean(a) && a !== id)
    const timestamps = errors.map(([ts]) => ts)
    return [
      {
        id,
        name: appConfig[id].name,
        initial: appConfig[id].initial,
        team: first.teamDisplayName ?? first.team,
        language: primaryLanguage(own),
        health: worst(own.map((s) => s.status), statusRank, 'ok'),
        upState: worstUp(own.map((s) => s.up.state)),
        availability30d: availabilities.length ? Math.min(...availabilities) : null,
        errorRatePct: Math.max(...own.map((s) => s.errorRate.now)),
        // Latency is milliseconds on the wire; the dashboard speaks seconds.
        p95Seconds: Math.max(...own.map((s) => s.latencyP95.now)) / 1000,
        openIncidents: own.reduce((sum, s) => sum + s.openIncidents, 0),
        mttrMinutes: mttrs.length ? mttrs.reduce((a, b) => a + b, 0) / mttrs.length : null,
        usersAffected: own.reduce((sum, s) => sum + s.usersAffected, 0),
        lastCheckSecondsAgo: Math.max(
          0,
          Math.round(Math.min(...own.map((s) => asOfMs - Date.parse(s.up.lastCheckAt))) / 1000),
        ),
        availabilitySeries30d: daily.map(([, v]) => v),
        errorRateSeries24h: errors.map(([, v]) => v),
        latencySeries24h: latency.map(([, v]) => v / 1000),
        seriesEndsAt: timestamps[timestamps.length - 1] ?? asOf,
        seriesTimestamps: timestamps,
        dependsOn: [...new Set(own.flatMap((s) => external(s.uses)))],
        usedBy: [...new Set(own.flatMap((s) => external(s.usedBy)))],
        services: own,
      } satisfies AppView,
    ]
  })
}

const rank = (language: string) => {
  const index = langOrder.indexOf(language)
  return index === -1 ? langOrder.length : index
}

/** Groups apps by language group in the design's order (Java, .NET, Go, then others). */
export function groupByLanguage(apps: AppView[]): { language: string; apps: AppView[] }[] {
  const languages = [...new Set(apps.map((a) => a.language))].sort((a, b) => rank(a) - rank(b))
  return languages.map((language) => ({ language, apps: apps.filter((a) => a.language === language) }))
}
