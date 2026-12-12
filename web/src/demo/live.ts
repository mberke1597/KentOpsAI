// Simulated "today" view for presentations. Every function takes the real BFF answer and the current time and
// fills in what a young cluster does not have yet (a day of history, traffic numbers). Incidents, fix PRs and
// knowledge cards are never invented. Values are a pure function of (input, now), so they move smoothly.
import type {
  AgentStatus,
  AiUsage,
  AlarmStats,
  ExecutiveSummary,
  Kpis,
  ServiceOverview,
} from '../api/types'

const HOUR = 3_600_000
const TICK = 3000

/** Stable pseudo-random number in [0, 1) for a key. */
function rand(key: string): number {
  let h = 2166136261
  for (let i = 0; i < key.length; i++) h = Math.imul(h ^ key.charCodeAt(i), 16777619)
  h = Math.imul(h ^ (h >>> 15), 2246822507)
  h = Math.imul(h ^ (h >>> 13), 3266489909)
  return ((h ^ (h >>> 16)) >>> 0) / 4294967296
}

const round = (v: number, d = 2) => Math.round(v * 10 ** d) / 10 ** d
/** base ± spread, changing on every tick. */
const wobble = (key: string, now: number, base: number, spread: number) =>
  Math.max(0, base + (rand(`${key}:${Math.floor(now / TICK)}`) - 0.5) * 2 * spread)

/** Timestamps of `count` hourly points ending now. */
const hours = (now: number, count: number) =>
  Array.from({ length: count }, (_, i) => new Date(now - (count - 1 - i) * HOUR).toISOString())
/** Key of the clock hour of a timestamp: history keeps its value while the window slides. */
const hourKey = (ts: string) => ts.slice(0, 13)

export function demoServices(services: ServiceOverview[], now: number): ServiceOverview[] {
  return services.map((s) => {
    const sick = s.status !== 'ok'
    const bad = s.status === 'bad'
    const realError = s.errorRate.now
    const realLatency = s.latencyP95.now
    const baseLatency = realLatency > 0 && !sick ? realLatency : 60 + rand(`${s.id}:lat`) * 400
    const ts = hours(now, 24)

    const errors = ts.map((t, i) => ({ ts: t, value: round(0.1 + rand(`${s.id}:e:${hourKey(t)}`) * 0.5 + (sick && i >= 21 ? (i - 20) * (bad ? 7 : 1.4) : 0)) }))
    const latency = ts.map((t, i) => ({ ts: t, value: Math.round(baseLatency * (0.85 + rand(`${s.id}:l:${hourKey(t)}`) * 0.3) * (sick && i >= 21 ? 1 + (i - 20) * (bad ? 2.5 : 0.6) : 1)) }))
    const errorNow = round(wobble(`${s.id}:en`, now, sick ? Math.max(realError, bad ? 21 : 4) : Math.max(realError, 0.3), sick ? 1.5 : 0.15))
    const latencyNow = Math.round(wobble(`${s.id}:ln`, now, sick ? Math.max(realLatency, baseLatency * (bad ? 8 : 3)) : baseLatency, baseLatency * 0.08))
    errors[23]!.value = errorNow
    latency[23]!.value = latencyNow

    // One availability point per hour of the last day; the sick ones dip in the last hours.
    const availability = ts.map((t, i) => ({ date: t, value: round(Math.min(100, 99.92 + rand(`${s.id}:a:${hourKey(t)}`) * 0.08 - (sick && i >= 21 ? (i - 20) * (bad ? 1.6 : 0.2) : 0))) }))
    const percent = availability.reduce((sum, p) => sum + p.value, 0) / availability.length

    return {
      ...s,
      up: {
        ...s.up,
        state: bad ? 'partial' : 'up',
        lastCheckAt: new Date(now - (Math.floor(now / 1000 + rand(s.id) * 10) % 10) * 1000).toISOString(),
      },
      availability: { percent30d: round(percent), daily: availability },
      errorRate: { ...s.errorRate, now: errorNow, hourly: errors },
      latencyP95: { ...s.latencyP95, now: latencyNow, hourly: latency },
      usersAffected: sick ? Math.max(s.usersAffected, Math.round(wobble(`${s.id}:u`, now, bad ? 1800 : 300, 60))) : s.usersAffected,
    }
  })
}

const HOURS_SHOWN = 8

/** Alerts opened and closed per hour today; the open ones are the real ones. */
export function demoAlarms(real: AlarmStats, now: number): AlarmStats {
  const ts = hours(now, HOURS_SHOWN)
  const weeks = ts.map((t, i) => {
    const opened = Math.round(14 + rand(`al:${hourKey(t)}`) * 30)
    // The running hour fills up minute by minute.
    const share = i === HOURS_SHOWN - 1 ? 0.3 + ((now % HOUR) / HOUR) * 0.7 : 1
    const count = Math.round(opened * share)
    return { weekStart: t, opened: count, closed: Math.max(0, count - Math.round(rand(`cl:${hourKey(t)}`) * 3)) }
  })
  const opened = weeks.reduce((sum, w) => sum + w.opened, 0) + real.thisWeek.opened
  const open = real.thisWeek.open
  const closedByAi = Math.round((opened - open) * 0.87)
  const incidents = Math.max(real.reduction.incidents, 1)
  return {
    thisWeek: { opened, closedByAi, closedByTeam: opened - open - closedByAi, open },
    weeks,
    reduction: { alerts: opened, incidents, ratio: round(opened / incidents, 1) },
  }
}

export function demoKpis(real: Kpis, now: number): Kpis {
  const ts = hours(now, HOURS_SHOWN)
  const today = real.weeks[real.weeks.length - 1]?.incidentCount ?? 0
  return {
    weeks: ts.map((t, i) => {
      const k = hourKey(t)
      const better = 1 - i / (HOURS_SHOWN * 2)
      return {
        weekStart: t,
        mttrMinutes: Math.round((52 + rand(`m:${k}`) * 8) * better),
        timeToDetectMinutes: round((6 + rand(`d:${k}`) * 2) * better, 1),
        incidentCount: i === HOURS_SHOWN - 1 ? today : Math.round(rand(`i:${k}`) * 2),
        aiResponseSeconds: round(wobble(`ai:${k}`, i === HOURS_SHOWN - 1 ? now : 0, 2.6 * better + 0.4, 0.2), 1),
      }
    }),
  }
}

/** Token and GPU use since local midnight (Istanbul, UTC+3), growing while you watch. */
export function demoAiUsage(real: AiUsage, now: number): AiUsage {
  const seconds = ((now + 3 * HOUR) % (24 * HOUR)) / 1000 + 6 * 3600
  const total = Math.round(real.tokens.total + seconds * 6.5)
  const gpuSeconds = real.gpuSeconds + seconds * 0.09
  const requests = Math.round(real.requests + seconds / 70)
  return {
    ...real,
    range: '24h',
    tokens: { prompt: Math.round(total * 0.85), completion: Math.round(total * 0.15), total },
    requests,
    gpuSeconds,
    cost: { ...real.cost, perIncident: 3.2 },
    budget: { ...real.budget, usedPercent: round((gpuSeconds / (real.budget.limitGpuSeconds || 108_000)) * 100, 1) },
    hourly: hours(now, 24).map((ts) => ({ ts, value: Math.round(1200 + rand(`t:${hourKey(ts)}`) * 3000) })),
  }
}

export function demoAgents(agents: AgentStatus[], now: number): AgentStatus[] {
  const minute = Math.floor(now / 60_000)
  return agents.map((a) => {
    if (a.kind === 'stub') return a
    const turn = Math.floor(now / 12_000 + rand(a.id) * 4) % 4
    return {
      ...a,
      state: turn < 2 ? 'running' : 'idle',
      lastRunAt: new Date(now - (turn < 2 ? 0 : (1 + turn) * 60_000)).toISOString(),
      tasksHandled: a.tasksHandled + Math.round(20 + rand(a.id) * 60) + (minute % 60),
    }
  })
}

/** The server words its sentences per week; everything in the demo happened today. */
export const demoSummary = (real: ExecutiveSummary, now: number): ExecutiveSummary => ({
  ...real,
  generatedAt: new Date(now).toISOString(),
  items: real.items.map((item) => ({ ...item, textTr: item.textTr.replace(/Bu hafta/g, 'Bugün') })),
})
