// Mock data for the executive dashboard (MSW), shaped like contracts/bff-api.openapi.yaml 1.0.0.
// Services, teams and languages follow contracts/topology.yaml and loggen (ispark-*, istanbulkart-*,
// metro-*, tkm-*, odeme-*); stub-odeme is .NET.
import type {
  AgentStatus,
  AiUsage,
  AlarmStats,
  ExecutiveSummary,
  FixPr,
  IncidentDetail,
  IncidentSummary,
  Kpis,
  MapFeature,
  MapFeatureCollection,
  MapFeatureKind,
  Overview,
  ServiceOverview,
  ServiceRef,
  ServiceStatus,
  SkillCardSummary,
  Team,
  Topology,
} from '../api/types'

/** The fixed "now" of the mock world: 12 Aralık 2026, 14:30 Istanbul time (11:30 UTC). */
export const MOCK_NOW = '2026-12-12T11:30:30.000Z'
const nowMs = Date.parse(MOCK_NOW)
const minutesAgo = (m: number) => new Date(nowMs - m * 60_000).toISOString()

function rng(seed: number) {
  let s = seed | 0
  return () => {
    s = (s + 0x6d2b79f5) | 0
    let t = Math.imul(s ^ (s >>> 15), 1 | s)
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296
  }
}
const noise = (seed: number, n: number, base: number, amp: number) => {
  const r = rng(seed)
  return Array.from({ length: n }, () => Math.max(0, +(base + (r() - 0.5) * amp).toFixed(2)))
}

type Kind = ServiceOverview['serviceType']
interface Def {
  id: string
  name: string
  type: Kind
  language: string
  runtime: string
  uses?: string[]
}
interface AppDef {
  team: string
  teamName: string
  namespace: string
  seed: number
  /** Service that carries the app's problem numbers. */
  key: string
  status: ServiceStatus
  up: ServiceOverview['up']['state']
  availability: number
  errorRate: number
  p95Seconds: number
  mttr: number
  users: number
  services: Def[]
}

const d = (id: string, name: string, type: Kind, language: string, runtime: string, uses?: string[]): Def => ({
  id,
  name,
  type,
  language,
  runtime,
  uses,
})

const appDefs: AppDef[] = [
  {
    team: 'otopark',
    teamName: 'Otopark Ekibi',
    namespace: 'ispark',
    seed: 11,
    key: 'ispark-payment-service',
    status: 'warn',
    up: 'up',
    availability: 99.71,
    errorRate: 3.1,
    p95Seconds: 2.2,
    mttr: 35,
    users: 1900,
    services: [
      d('ispark-mobile-bff', 'İSPARK Mobil BFF', 'gateway', 'nodejs', 'Node.js 22', ['ispark-park-service', 'ispark-payment-service']),
      d('ispark-park-service', 'İSPARK Otopark Servisi', 'api', 'java', 'Java 21', ['ispark-postgres']),
      d('ispark-payment-service', 'İSPARK Ödeme Servisi', 'api', 'java', 'Java 21', ['odeme-api', 'ispark-postgres']),
      d('ispark-occupancy-sync', 'İSPARK Doluluk Eşitleme', 'worker', 'python', 'Python 3.12', ['ispark-postgres']),
      d('ispark-postgres', 'İSPARK Veritabanı', 'db', 'postgresql', 'PostgreSQL 15'),
      d('ispark-cicd', 'İSPARK CI/CD', 'worker', 'argo', 'Argo CD'),
    ],
  },
  {
    team: 'trafik',
    teamName: 'Trafik Ekibi',
    namespace: 'tkm',
    seed: 23,
    key: 'tkm-probe-ingest',
    status: 'warn',
    up: 'up',
    availability: 99.8,
    errorRate: 4.6,
    p95Seconds: 2.9,
    mttr: 29,
    users: 0,
    services: [
      d('tkm-webapi', 'TKM Web API', 'api', 'dotnet', '.NET 10', ['tkm-index-calculator', 'tkm-postgres']),
      d('tkm-probe-ingest', 'TKM Prob Alımı', 'worker', 'java', 'Java 21', ['tkm-postgres']),
      d('tkm-signal-gw', 'TKM Sinyal Geçidi', 'gateway', 'java', 'Java 21'),
      d('tkm-index-calculator', 'TKM Trafik İndeksi', 'worker', 'python', 'Python 3.12', ['tkm-probe-ingest', 'tkm-postgres']),
      d('tkm-netmon', 'TKM Ağ İzleme', 'worker', 'python', 'Python 3.12'),
      d('tkm-postgres', 'TKM Veritabanı', 'db', 'postgresql', 'PostgreSQL 15'),
    ],
  },
  {
    team: 'ulasim',
    teamName: 'Ulaşım Ekibi',
    namespace: 'istanbulkart',
    seed: 37,
    key: 'istanbulkart-topup-service',
    status: 'warn',
    up: 'up',
    availability: 99.62,
    errorRate: 2.4,
    p95Seconds: 1.8,
    mttr: 41,
    users: 5200,
    services: [
      d('istanbulkart-mobile-api', 'İstanbulkart Mobil API', 'gateway', 'go', 'Go 1.23', ['istanbulkart-wallet-service', 'istanbulkart-topup-service', 'istanbulkart-qr-service']),
      d('istanbulkart-qr-service', 'İstanbulkart QR Servisi', 'api', 'go', 'Go 1.23', ['istanbulkart-redis']),
      d('istanbulkart-wallet-service', 'İstanbulkart Cüzdan Servisi', 'api', 'go', 'Go 1.23', ['istanbulkart-postgres']),
      d('istanbulkart-topup-service', 'İstanbulkart Bakiye Yükleme', 'api', 'go', 'Go 1.23', ['odeme-api', 'istanbulkart-postgres']),
      d('istanbulkart-settlement-job', 'İstanbulkart Mutabakat İşi', 'worker', 'go', 'Go 1.23', ['istanbulkart-postgres']),
      d('istanbulkart-reconcile-job', 'İstanbulkart Uzlaştırma İşi', 'worker', 'go', 'Go 1.23', ['istanbulkart-postgres']),
      d('istanbulkart-redis', 'İstanbulkart Önbellek', 'db', 'c', 'Redis 7.2'),
      d('istanbulkart-postgres', 'İstanbulkart Veritabanı', 'db', 'postgresql', 'PostgreSQL 15'),
    ],
  },
  {
    team: 'ulasim',
    teamName: 'Ulaşım Ekibi',
    namespace: 'metro-digital',
    seed: 41,
    key: 'metro-timetable-service',
    status: 'ok',
    up: 'up',
    availability: 99.96,
    errorRate: 0.2,
    p95Seconds: 0.6,
    mttr: 22,
    users: 0,
    services: [
      d('metro-mobile-api', 'Metro Mobil API', 'gateway', 'dotnet', '.NET 10', ['metro-timetable-service', 'metro-status-service']),
      d('metro-timetable-service', 'Metro Sefer Saatleri', 'api', 'dotnet', '.NET 10', ['metro-postgres', 'metro-redis']),
      d('metro-status-service', 'Metro Hat Durumu', 'api', 'dotnet', '.NET 10', ['metro-redis']),
      d('metro-push-service', 'Metro Bildirim Servisi', 'worker', 'nodejs', 'Node.js 22'),
      d('metro-equipment-sync', 'Metro Ekipman Eşitleme', 'worker', 'dotnet', '.NET 10', ['metro-postgres']),
      d('metro-redis', 'Metro Önbellek', 'db', 'c', 'Redis 7.2'),
      d('metro-postgres', 'Metro Veritabanı', 'db', 'postgresql', 'PostgreSQL 15'),
    ],
  },
  {
    team: 'odeme',
    teamName: 'Ödeme Ekibi',
    namespace: 'demo-city',
    seed: 53,
    key: 'odeme-api',
    status: 'bad',
    up: 'partial',
    availability: 98.71,
    errorRate: 31,
    p95Seconds: 11.8,
    mttr: 47,
    users: 3800,
    services: [
      d('odeme-web', 'Ödeme Web', 'web', 'dotnet', '.NET 10', ['odeme-api']),
      d('odeme-api', 'Ödeme API (stub-odeme)', 'api', 'dotnet', '.NET 10', ['odeme-db']),
      d('odeme-db', 'Ödeme Veritabanı', 'db', 'postgresql', 'PostgreSQL 15'),
    ],
  },
]

const allDefs = appDefs.flatMap((a) => a.services.map((s) => ({ app: a, def: s })))
const statusOf = (id: string): ServiceStatus => {
  const found = allDefs.find((x) => x.def.id === id)
  if (!found) return 'ok'
  return found.def.id === found.app.key ? found.app.status : 'ok'
}
const ref = (id: string): ServiceRef => ({
  id,
  displayName: allDefs.find((x) => x.def.id === id)?.def.name ?? id,
  status: statusOf(id),
})

const hourTs = (i: number) => new Date(Date.parse('2026-12-12T11:00:00Z') - (23 - i) * 3_600_000).toISOString()
const dayDate = (i: number) => new Date(Date.parse('2026-12-12T00:00:00Z') - (29 - i) * 86_400_000).toISOString().slice(0, 10)

const analysis = (n: number, summary: string, confidence: number) => ({
  id: `a0000000-0000-4000-8000-00000000000${n}`,
  hypothesis: summary,
  plainSummaryTr: summary,
  confidence,
  needsReview: confidence < 0.85,
  model: 'qwen2.5:7b',
  createdAt: minutesAgo(30),
})

export const incidents: IncidentDetail[] = [
  {
    id: '6f1d3f64-0000-4000-8000-000000000031',
    number: 31,
    displayId: 'INC-0031',
    status: 'analyzing',
    title: 'Kartla ödemeler başarısız',
    team: 'odeme',
    services: ['odeme-api', 'odeme-db'],
    severity: 'critical',
    createdAt: minutesAgo(44),
    updatedAt: minutesAgo(3),
    latestAnalysis: analysis(1, "Kök neden (güven %87): 14.32 yayınında veritabanı bağlantı sınırı 120'den 40'a düşürüldü.", 0.87),
    summaryTr: "Kartla ödemelerin %31'i başarısız.",
    usersAffected: 3800,
    alertCount: 34,
    fixPrState: 'waiting',
    alerts: [
      {
        alertId: 'b0000000-0000-4000-8000-000000000001',
        alertname: 'OdemeHataOraniYuksek',
        service: 'odeme-api',
        severity: 'critical',
        status: 'firing',
        startsAt: minutesAgo(44),
        summary: 'Kartla ödeme isteklerinin %31’i hata veriyor.',
      },
    ],
  },
  {
    id: '6f1d3f64-0000-4000-8000-000000000032',
    number: 32,
    displayId: 'INC-0032',
    status: 'open',
    title: 'Otopark ödemesi alınamıyor',
    team: 'otopark',
    services: ['ispark-payment-service'],
    severity: 'warning',
    createdAt: minutesAgo(41),
    updatedAt: minutesAgo(5),
    latestAnalysis: analysis(2, 'Ödeme hizmetine bağlı; aynı kök neden.', 0.8),
    summaryTr: 'Ödeme hizmetine bağlı; aynı kök neden.',
    usersAffected: 1900,
    alertCount: 6,
    fixPrState: null,
    alerts: [],
  },
  {
    id: '6f1d3f64-0000-4000-8000-000000000033',
    number: 33,
    displayId: 'INC-0033',
    status: 'open',
    title: 'İstanbulkart bakiye yükleme hata veriyor',
    team: 'ulasim',
    services: ['istanbulkart-topup-service'],
    severity: 'warning',
    createdAt: minutesAgo(39),
    updatedAt: minutesAgo(6),
    latestAnalysis: analysis(3, 'Ödeme hizmetine bağlı; aynı kök neden.', 0.8),
    summaryTr: 'Ödeme hizmetine bağlı; aynı kök neden.',
    usersAffected: 5200,
    alertCount: 5,
    fixPrState: null,
    alerts: [],
  },
  {
    id: '6f1d3f64-0000-4000-8000-000000000034',
    number: 34,
    displayId: 'INC-0034',
    status: 'analyzing',
    title: 'Trafik indeksi güncellenmiyor (bayat veri)',
    team: 'trafik',
    services: ['tkm-probe-ingest', 'tkm-index-calculator'],
    severity: 'warning',
    createdAt: minutesAgo(38),
    updatedAt: minutesAgo(4),
    latestAnalysis: analysis(4, 'Kök neden (güven %82): iett-avl-feed sertifikasının süresi doldu; veri alımı bağlanamıyor.', 0.82),
    summaryTr: 'Trafik indeksi 38 dakikadır güncellenmiyor.',
    usersAffected: 0,
    alertCount: 4,
    fixPrState: null,
    alerts: [],
  },
]

export const incidentSummaries: IncidentSummary[] = incidents.map(({ alerts: _alerts, ...rest }) => rest)

const openIncidentCount = (id: string) =>
  incidents.filter((i) => i.status !== 'resolved' && i.services.includes(id)).length

function serviceOf(app: AppDef, def: Def): ServiceOverview {
  const isKey = def.id === app.key
  const unhealthy = isKey && app.status !== 'ok'
  const seed = app.seed + def.id.length
  const errors = noise(seed + 1, 24, isKey ? Math.max(app.errorRate / (unhealthy ? 6 : 1), 0.15) : 0.2, unhealthy ? 0.8 : 0.15)
  const latency = noise(seed + 2, 24, unhealthy ? 1.2 : 0.4, 0.3)
  if (isKey && app.status === 'bad') {
    ;[12, 24, 31].forEach((v, i) => (errors[21 + i] = v))
    ;[4.2, 8.9, 11.8].forEach((v, i) => (latency[21 + i] = v))
  } else if (isKey && app.status === 'warn') {
    errors[22] = +(app.errorRate * 0.8).toFixed(2)
    errors[23] = app.errorRate
    latency[22] = +(app.p95Seconds * 0.8).toFixed(2)
    latency[23] = app.p95Seconds
  } else if (isKey) {
    errors[23] = app.errorRate
    latency[23] = app.p95Seconds
  }
  const daily = noise(seed + 3, 30, 99.9, 0.15).map((v, i) =>
    Math.min(100, i === 29 && isKey ? app.availability : Math.max(v, app.availability + 0.05)),
  )
  return {
    id: def.id,
    displayName: def.name,
    team: app.team,
    teamDisplayName: app.teamName,
    namespace: app.namespace,
    serviceType: def.type,
    language: def.language,
    runtime: def.runtime,
    synthetic: false,
    status: isKey ? app.status : 'ok',
    up: {
      state: isKey ? app.up : 'up',
      lastCheckAt: new Date(nowMs - 30_000).toISOString(),
      instancesUp: isKey && app.up === 'partial' ? 1 : 2,
      instancesTotal: 2,
    },
    availability: {
      percent30d: isKey ? app.availability : +(99.95 + (seed % 5) / 100).toFixed(2),
      daily: daily.map((value, i) => ({ date: dayDate(i), value })),
    },
    errorRate: { now: errors[23] ?? 0, unit: 'percent', hourly: errors.map((value, i) => ({ ts: hourTs(i), value })) },
    latencyP95: {
      now: Math.round((latency[23] ?? 0) * 1000),
      unit: 'ms',
      hourly: latency.map((value, i) => ({ ts: hourTs(i), value: Math.round(value * 1000) })),
    },
    openIncidents: openIncidentCount(def.id),
    mttrMinutes: isKey ? app.mttr : null,
    usersAffected: isKey ? app.users : 0,
    uses: (def.uses ?? []).map(ref),
    usedBy: allDefs.filter((x) => (x.def.uses ?? []).includes(def.id)).map((x) => ref(x.def.id)),
    externalDependencies: def.id === 'tkm-probe-ingest' ? ['iett-avl-feed'] : [],
  }
}

export const services: ServiceOverview[] = appDefs.flatMap((app) => app.services.map((def) => serviceOf(app, def)))

export const teams: Team[] = [...new Set(appDefs.map((a) => a.team))].map((id) => {
  const apps = appDefs.filter((a) => a.team === id)
  const ids = apps.flatMap((a) => a.services.map((s) => s.id))
  const statuses = ids.map(statusOf)
  return {
    id,
    displayName: apps[0]?.teamName ?? id,
    status: statuses.includes('bad') ? 'bad' : statuses.includes('warn') ? 'warn' : 'ok',
    serviceIds: ids,
    openIncidents: ids.reduce((n, s) => n + openIncidentCount(s), 0),
  }
})

export const topology: Topology = {
  nodes: services.map((s) => ({ id: s.id, displayName: s.displayName, team: s.team, serviceType: s.serviceType, status: s.status })),
  edges: services.flatMap((s) => s.uses.map((u) => ({ from: s.id, to: u.id }))),
}

export const overview: Overview = {
  generatedAt: MOCK_NOW,
  cityStatus: 'bad',
  serviceCounts: {
    total: services.length,
    ok: services.filter((s) => s.status === 'ok').length,
    warn: services.filter((s) => s.status === 'warn').length,
    bad: services.filter((s) => s.status === 'bad').length,
  },
  upCounts: { up: services.length - 1, partial: 1, down: 0 },
  openIncidents: incidentSummaries.length,
  teams,
  activeIncidents: incidentSummaries,
  kpis: {
    alertToIncidentRatio: { value: 45.8, previous: 38, unit: 'ratio' },
    mttrMinutes: { value: 38, previous: 52, unit: 'minutes' },
    timeToDetectMinutes: { value: 3.4, previous: 9.1, unit: 'minutes' },
    aiResponseSeconds: { value: 2.1, previous: 2.4, unit: 'seconds' },
  },
  local: { localModelRatio: 1, externalCalls: 0 },
}

export const summary: ExecutiveSummary = {
  generatedAt: MOCK_NOW,
  generatedBy: 'rules',
  items: [
    { id: 'genel', tone: 'bad', textTr: "5 uygulamanın 5'i de ayakta. Ödeme kısmi kesintide: kartla ödemelerin %31'i 44 dakikadır başarısız.", incidentId: incidents[0]?.id ?? null, serviceId: 'odeme-api' },
    { id: 'karar', tone: 'warn', textTr: '#12 numaralı düzeltme (bağlantı sınırını yeniden 120 yapmak) onayınızı bekliyor. Onaylanırsa tahmini düzelme 15.10.', incidentId: incidents[0]?.id ?? null, serviceId: null },
    { id: 'etki', tone: 'warn', textTr: 'İSPARK otopark ödemesi ve İstanbulkart bakiye yükleme çalışmıyor; yaklaşık 3.800 ödeme denemesi etkilendi. Metro normal; trafik indeksi bayat veri gösteriyor.', incidentId: null, serviceId: null },
    { id: 'kok', tone: 'info', textTr: "14.32 yayınında ödeme veritabanının bağlantı sınırı 120'den 40'a düşürüldü (yapay zekâ güveni %87). Trafikteki sorun ayrı: iett-avl-feed sertifikası doldu.", incidentId: null, serviceId: null },
    { id: 'hafta', tone: 'good', textTr: "Olay sayısı 14'ten 11'e, ortalama çözüm süresi 52'den 38 dakikaya indi. 412 alarmın 389'u kapatıldı.", incidentId: null, serviceId: null },
  ],
}

const weekStarts = ['2026-10-19', '2026-10-26', '2026-11-02', '2026-11-09', '2026-11-16', '2026-11-23', '2026-11-30', '2026-12-07']

export const kpis: Kpis = {
  weeks: weekStarts.map((weekStart, i) => ({
    weekStart,
    mttrMinutes: [74, 69, 66, 61, 55, 49, 52, 38][i] ?? null,
    timeToDetectMinutes: [12.4, 11.8, 10.9, 10.1, 9.6, 9.4, 9.1, 3.4][i] ?? null,
    incidentCount: [19, 17, 18, 15, 16, 13, 14, 11][i] ?? 0,
    aiResponseSeconds: [3.1, 2.9, 2.8, 2.7, 2.6, 2.5, 2.4, 2.1][i] ?? null,
  })),
}

export const alarmStats: AlarmStats = {
  thisWeek: { opened: 412, closedByAi: 341, closedByTeam: 48, open: 23 },
  weeks: weekStarts.map((weekStart, i) => ({
    weekStart,
    opened: [538, 511, 497, 470, 455, 431, 446, 412][i] ?? 0,
    closed: [529, 506, 490, 466, 449, 428, 440, 389][i] ?? 0,
  })),
  reduction: { alerts: 412, incidents: 9, ratio: 45.8 },
}

const gitea = (n: number) => `http://gitea.localhost/ibb/city-manifests/pulls/${n}`
const fixPr = (
  n: number,
  service: string,
  team: string,
  title: string,
  state: FixPr['state'],
  approver: string | null,
  createdAt: string,
  mergedAt: string | null,
): FixPr => ({
  id: `0a1b2c3d-aaaa-4bbb-8ccc-0000000000${String(n).padStart(2, '0')}`,
  number: n,
  title,
  repo: 'ibb/city-manifests',
  kind: 'config_change',
  service,
  team,
  state,
  approver,
  url: gitea(n),
  createdAt,
  mergedAt,
})

export const fixPrs: FixPr[] = [
  {
    ...fixPr(12, 'odeme-api', 'odeme', 'Veritabanı bağlantı sınırını 120’ye geri al', 'waiting', null, minutesAgo(30), null),
    incidentId: incidents[0]?.id ?? null,
    incidentNumber: 31,
  },
  fixPr(11, 'odeme-api', 'odeme', 'Ödeme imajını bir önceki sürüme sabitle', 'merged', 'Nöbetçi operatör', '2026-12-09T08:00:00Z', '2026-12-09T08:20:00Z'),
  fixPr(10, 'ispark-park-service', 'otopark', 'Doluluk servisinde önbellek süresini 60 sn yap', 'merged', 'Otopark ekibi', '2026-12-05T09:00:00Z', '2026-12-05T09:30:00Z'),
  fixPr(9, 'istanbulkart-topup-service', 'ulasim', 'Bakiye yükleme servisinde yeniden deneme sayısını 3’e indir', 'merged', 'Ulaşım ekibi', '2026-12-02T10:00:00Z', '2026-12-02T10:40:00Z'),
  fixPr(8, 'metro-timetable-service', 'ulasim', 'Sefer saatleri servisine ikinci kopya ekle', 'merged', 'Ulaşım ekibi', '2026-11-28T10:00:00Z', '2026-11-28T10:25:00Z'),
]

const card = (
  id: string,
  title: string,
  team: string,
  useCount: number,
  usedByServices: string[],
  role: 'source' | 'reused',
): SkillCardSummary => ({
  id,
  title,
  team,
  status: 'approved',
  useCount,
  usedByServices,
  incidents: [{ incidentId: incidents[0]?.id ?? '', number: 31, role }],
  updatedAt: '2026-12-10T10:00:00Z',
})

export const skillCards: SkillCardSummary[] = [
  card('sc-istanbulkart-pool', 'Bağlantı havuzu dolunca yeniden başlatma döngüsü', 'ulasim', 3, ['odeme-api', 'ispark-payment-service'], 'reused'),
  card('sc-metro-cert', 'Dış servis sertifikası dolunca bağlantı hatası', 'ulasim', 2, ['tkm-probe-ingest'], 'reused'),
  card('sc-odeme-revert', 'Hatalı yayından sonra imajı geri sabitleme', 'odeme', 4, ['istanbulkart-topup-service'], 'source'),
  card('sc-ispark-cache', 'Önbellek süresi kısa kalınca veritabanı yükü', 'otopark', 1, ['metro-timetable-service'], 'source'),
]

export const agents: AgentStatus[] = [
  { id: 'orchestrator', displayName: 'Orkestratör', kind: 'orchestrator', state: 'running', currentTask: 'Alarm fırtınasını olaya çeviriyor', lastRunAt: minutesAgo(2), tasksHandled: 128, successRate: 0.96, avgLatencyMs: 2100 },
  { id: 'monitoring', displayName: 'İzleme ajanı', kind: 'monitoring', state: 'running', currentTask: 'INC-0034 için kök neden arıyor', lastRunAt: minutesAgo(3), tasksHandled: 412, successRate: 0.93, avgLatencyMs: 21000 },
  { id: 'suggestion', displayName: 'Öneri ajanı', kind: 'suggestion', state: 'idle', currentTask: null, lastRunAt: minutesAgo(5), tasksHandled: 96, successRate: 0.9, avgLatencyMs: 14000 },
  { id: 'postmortem', displayName: 'Olay sonrası ajanı', kind: 'postmortem', state: 'offline', currentTask: null, lastRunAt: null, tasksHandled: 0, successRate: null, avgLatencyMs: null },
  { id: 'stub-agent', displayName: 'Yedek (stub) ajan', kind: 'stub', state: 'idle', currentTask: null, lastRunAt: minutesAgo(190), tasksHandled: 37, successRate: 0.7, avgLatencyMs: 800 },
]

export const aiUsage: AiUsage = {
  range: '30d',
  model: { name: 'qwen2.5:7b', profile: 'q4_K_M, 8 GB VRAM, RTX 4070', embeddingModel: 'bge-m3', local: true },
  tokens: { prompt: 1_560_000, completion: 280_000, total: 1_840_000 },
  requests: 1834,
  gpuSeconds: 136_800,
  cost: { estimate: 73.6, currency: 'TRY', perIncident: 3.2, method: 'gpuSeconds x rate' },
  budget: { limitGpuSeconds: 259_200, usedPercent: 52.8 },
  byAgent: [
    { agent: 'monitoring', tokens: 1_300_000, gpuSeconds: 98_000, requests: 1100 },
    { agent: 'suggestion', tokens: 420_000, gpuSeconds: 30_000, requests: 560 },
    { agent: 'orchestrator', tokens: 120_000, gpuSeconds: 8_800, requests: 174 },
  ],
  hourly: Array.from({ length: 24 }, (_, i) => ({ ts: hourTs(i), value: 1200 + ((i * 37) % 11) * 300 })),
  local: { externalCalls: 0, piiMasked: 312 },
}

// --- Map (proposed GET /bff/map/features) ---------------------------------------------------------
// Real coordinates (İBB open data, see src/data/geo/README.md). Status comes from the owning service; the
// mock lets an incident touch only part of the locations (e.g. some car parks' payment terminals).
type GeoPoints = { features: { geometry: { coordinates: number[] }; properties: Record<string, string | number> }[] }

const locationStatus = (serviceId: string, key: number, share: number): ServiceStatus =>
  statusOf(serviceId) === 'ok' || key % 100 >= share * 100 ? 'ok' : statusOf(serviceId)

export function buildMapFeatures(parks: GeoPoints, stations: GeoPoints, junctions: GeoPoints): MapFeatureCollection {
  const open = incidentSummaries.filter((i) => i.status !== 'resolved')
  const make = (
    src: GeoPoints,
    kind: MapFeatureKind,
    serviceId: string,
    share: number,
    detail: (p: Record<string, string | number>) => string,
  ) =>
    src.features.map((f): MapFeature => {
      const p = f.properties
      const status = locationStatus(serviceId, Number(p.id) * 37, share)
      const [lng = 0, lat = 0] = f.geometry.coordinates
      return {
        type: 'Feature',
        id: `${kind}-${p.id}`,
        geometry: { type: 'Point', coordinates: [lng, lat] },
        properties: {
          serviceId,
          kind,
          name: String(p.name),
          status,
          incidentIds: status === 'ok' ? [] : open.filter((i) => i.services.includes(serviceId)).map((i) => i.id),
          detail: detail(p),
        },
      }
    })
  return {
    type: 'FeatureCollection',
    features: [
      ...make(parks, 'park', 'ispark-payment-service', 0.45, (p) => `${p.district}, ${p.capacity} araçlık ${String(p.type).toLowerCase()}`),
      ...make(stations, 'station', 'metro-timetable-service', 1, (p) => `${p.line} hattı istasyonu`),
      ...make(junctions, 'junction', 'tkm-probe-ingest', 0.25, () => 'Sinyalize kavşak'),
    ],
  }
}
