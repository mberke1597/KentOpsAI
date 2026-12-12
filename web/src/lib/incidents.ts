import type { IncidentStatus, IncidentSummary } from '../api/types'

const OPEN_STATUSES: readonly IncidentStatus[] = ['open', 'analyzing', 'mitigating']

/** Open incidents (open, analyzing, mitigating), newest first. Resolved ones are hidden. */
export function selectOpenIncidents(incidents: IncidentSummary[]): IncidentSummary[] {
  return incidents
    .filter((incident) => OPEN_STATUSES.includes(incident.status))
    .sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt))
}
