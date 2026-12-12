// Wire types for the BFF public API (contracts/bff-api.openapi.yaml, camelCase JSON).

export type IncidentStatus = 'open' | 'analyzing' | 'mitigating' | 'resolved'
export type Severity = 'info' | 'warning' | 'critical'
export type AlertStatus = 'firing' | 'resolved'

export interface AnalysisView {
  id: string
  hypothesis: string
  plainSummaryTr: string
  confidence: number
  needsReview: boolean
  model: string
  createdAt: string
}

export interface IncidentSummary {
  id: string
  number: number
  status: IncidentStatus
  title: string
  team: string
  services: string[]
  severity: Severity
  createdAt: string
  updatedAt: string
  latestAnalysis?: AnalysisView | null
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
