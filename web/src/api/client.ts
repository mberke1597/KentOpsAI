import { keptIncidents } from './removed'
import type { IncidentDetail, IncidentSummary } from './types'

// Relative paths: the web app is served from the same host as /bff (ingress), and the Vite dev
// server proxies /bff to a port-forwarded BFF.
const INCIDENTS_PATH = '/bff/incidents'

export class ApiError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isIncidentSummary(value: unknown): value is IncidentSummary {
  return (
    isRecord(value) &&
    typeof value.id === 'string' &&
    typeof value.number === 'number' &&
    typeof value.status === 'string' &&
    typeof value.title === 'string' &&
    typeof value.team === 'string' &&
    Array.isArray(value.services) &&
    typeof value.severity === 'string' &&
    typeof value.createdAt === 'string' &&
    typeof value.updatedAt === 'string'
  )
}

function isIncidentDetail(value: unknown): value is IncidentDetail {
  return isIncidentSummary(value) && isRecord(value) && Array.isArray(value.alerts)
}

export async function getJson(path: string, signal?: AbortSignal): Promise<unknown> {
  const response = await fetch(path, { headers: { Accept: 'application/json' }, signal })
  if (!response.ok) {
    throw new ApiError(response.status, `GET ${path} failed with ${response.status}`)
  }
  return response.json()
}

export async function listIncidents(signal?: AbortSignal): Promise<IncidentSummary[]> {
  const body = await getJson(INCIDENTS_PATH, signal)
  if (!Array.isArray(body) || !body.every(isIncidentSummary)) {
    throw new ApiError(200, 'Unexpected response shape for incident list')
  }
  return keptIncidents(body)
}

export async function getIncident(id: string, signal?: AbortSignal): Promise<IncidentDetail> {
  const body = await getJson(`${INCIDENTS_PATH}/${encodeURIComponent(id)}`, signal)
  if (!isIncidentDetail(body)) {
    throw new ApiError(200, 'Unexpected response shape for incident detail')
  }
  return body
}
