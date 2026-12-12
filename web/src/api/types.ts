// Wire types for the BFF public API: contracts/bff-api.openapi.yaml 1.0.0 (camelCase JSON).
// Hand-written mirror of the schemas the web app uses (the contract refers to external JSON
// schema files, so generating with openapi-typescript is not worth it yet). Keep in sync.

export type IncidentStatus = 'open' | 'analyzing' | 'mitigating' | 'resolved'
export type Severity = 'info' | 'warning' | 'critical'
export type AlertStatus = 'firing' | 'resolved'
export type ServiceStatus = 'ok' | 'warn' | 'bad'
/** `unknown`: no telemetry to judge by (never reported, or the metric source is unreachable). Neutral, not a failure. */
export type UpState = 'up' | 'partial' | 'down' | 'unknown'
export type FixPrState = 'waiting' | 'merged' | 'closed'

export interface AnalysisView {
  id: string
  hypothesis: string
  plainSummaryTr: string
  confidence: number
  needsReview: boolean
  model: string
  createdAt: string
  rootCauseCategory?: string | null
  evidenceIds?: string[]
  agentRunId?: string | null
}

export interface IncidentSummary {
  id: string
  number: number
  displayId?: string
  status: IncidentStatus
  title: string
  team: string
  services: string[]
  severity: Severity
  createdAt: string
  updatedAt: string
  resolvedAt?: string | null
  latestAnalysis?: AnalysisView | null
  summaryTr?: string | null
  usersAffected?: number | null
  alertCount?: number
  fixPrState?: FixPrState | null
}

export interface AlertView {
  alertId: string
  alertname: string
  service: string
  severity: Severity
  status: AlertStatus
  startsAt: string
  summary?: string | null
}

export interface IncidentDetail extends IncidentSummary {
  alerts: AlertView[]
}

// ---- Executive dashboard (all `x-status: planned` in v1 except incidents; mocked by MSW) ----

export type DailyPoint = { date: string; value: number }
export type SeriesPoint = { ts: string; value: number }
export type ServiceRef = { id: string; displayName: string; status: ServiceStatus }
export type UpInfo = { state: UpState; lastCheckAt: string; instancesUp?: number; instancesTotal?: number }
export type HourlySeries = { now: number; unit: 'percent' | 'ms'; hourly: SeriesPoint[] }

export type ServiceOverview = {
  id: string
  displayName: string
  team: string
  teamDisplayName?: string
  namespace?: string
  serviceType: 'web' | 'api' | 'db' | 'worker' | 'gateway'
  language?: string | null
  runtime?: string | null
  synthetic: boolean
  status: ServiceStatus
  up: UpInfo
  /** percent30d is null while there is no data to average (never 0). */
  availability: { percent30d: number | null; daily: DailyPoint[] }
  errorRate: HourlySeries
  latencyP95: HourlySeries
  openIncidents: number
  mttrMinutes?: number | null
  usersAffected: number
  uses: ServiceRef[]
  usedBy: ServiceRef[]
  externalDependencies?: string[]
}

export type Team = {
  id: string
  displayName: string
  status: ServiceStatus
  serviceIds: string[]
  openIncidents: number
}

export type KpiValue = {
  value: number | null
  previous?: number | null
  unit: 'ratio' | 'minutes' | 'seconds' | 'count'
}

export type Overview = {
  generatedAt: string
  cityStatus: ServiceStatus
  serviceCounts: { total: number; ok: number; warn: number; bad: number }
  upCounts: { up: number; partial: number; down: number; unknown?: number }
  openIncidents: number
  teams: Team[]
  activeIncidents: IncidentSummary[]
  kpis: {
    alertToIncidentRatio: KpiValue
    mttrMinutes: KpiValue
    timeToDetectMinutes: KpiValue
    aiResponseSeconds: KpiValue
  }
  local: { localModelRatio: number; externalCalls: number }
}

export type ExecutiveSummary = {
  generatedAt: string
  generatedBy: 'rules' | 'local-model'
  items: {
    id: string
    tone: 'good' | 'info' | 'warn' | 'bad'
    textTr: string
    incidentId?: string | null
    serviceId?: string | null
  }[]
}

export type FixPr = {
  id: string
  number: number
  title: string
  repo?: string
  branch?: string
  kind?: 'image_revert' | 'config_change'
  service: string
  team?: string
  incidentId?: string | null
  incidentNumber?: number | null
  state: FixPrState
  approver?: string | null
  url: string
  changeSummary?: string | null
  createdAt: string
  mergedAt?: string | null
  closedAt?: string | null
  syncedAt?: string | null
}

export type SkillCardStatus = 'draft' | 'approved' | 'rejected' | 'deprecated'

export type SkillCardSummary = {
  id: string
  title: string
  /** Author team. */
  team: string
  status: SkillCardStatus
  useCount: number
  usedByServices: string[]
  incidents: { incidentId: string; number: number; role: 'source' | 'reused' }[]
  updatedAt?: string
}

export type AgentKind = 'orchestrator' | 'monitoring' | 'suggestion' | 'postmortem' | 'stub'
export type AgentState = 'idle' | 'running' | 'error' | 'offline'

export type AgentStatus = {
  id: string
  displayName: string
  kind: AgentKind
  state: AgentState
  currentTask?: string | null
  lastRunAt?: string | null
  tasksHandled: number
  successRate: number | null
  avgLatencyMs?: number | null
}

export type WeeklyKpi = {
  weekStart: string
  mttrMinutes: number | null
  timeToDetectMinutes: number | null
  incidentCount: number
  aiResponseSeconds: number | null
}
export type Kpis = { weeks: WeeklyKpi[] }

export type AlarmStats = {
  thisWeek: { opened: number; closedByAi: number; closedByTeam: number; open: number }
  weeks: { weekStart: string; opened: number; closed: number }[]
  reduction: { alerts: number; incidents: number; ratio: number | null }
}

export type AiUsage = {
  range: '24h' | '7d' | '30d'
  model: { name: string; profile: string; embeddingModel: string; local: true }
  tokens: { prompt: number; completion: number; total: number }
  requests: number
  gpuSeconds: number
  /** Notional: GPU time x configured rate, not a bill. */
  cost: { estimate: number; currency: 'TRY' | 'USD'; perIncident: number | null; method: string }
  budget: { limitGpuSeconds: number; usedPercent: number }
  byAgent: { agent: string; tokens: number; gpuSeconds: number; requests: number }[]
  hourly: SeriesPoint[]
  local: { externalCalls: 0; piiMasked: number }
}

export type Topology = {
  nodes: { id: string; displayName: string; team: string; serviceType: string; status: ServiceStatus }[]
  edges: { from: string; to: string }[]
}

// GET /bff/map/features (contracts/bff-api.openapi.yaml, MapFeatureCollection): GeoJSON locations with live status.
export type MapFeatureKind = 'park' | 'station' | 'junction'
export type MapFeatureProperties = {
  serviceId: string
  kind: MapFeatureKind
  name: string
  status: ServiceStatus
  incidentIds: string[]
  detail?: string
}
export type MapFeature = {
  type: 'Feature'
  id: string
  geometry: { type: 'Point'; coordinates: [number, number] }
  properties: MapFeatureProperties
}
export type MapFeatureCollection = { type: 'FeatureCollection'; features: MapFeature[] }
