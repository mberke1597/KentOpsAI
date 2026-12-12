// The panel has no "Ödeme" (.NET) application: everything the BFF reports about its services is dropped here,
// before any component sees it. The services themselves keep running and alerting in the cluster.
import type {
  ExecutiveSummary,
  FixPr,
  IncidentSummary,
  Overview,
  ServiceOverview,
  SkillCardSummary,
  Topology,
} from './types'

export const isRemoved = (service: string) => service.startsWith('odeme-')

/** True for an incident that only concerns removed services. */
const gone = (incident: Pick<IncidentSummary, 'services'>) =>
  incident.services.length > 0 && incident.services.every(isRemoved)

export const keptIncidents = <T extends IncidentSummary>(list: T[]): T[] => list.filter((i) => !gone(i))

export const keptServices = (services: ServiceOverview[]): ServiceOverview[] =>
  services
    .filter((s) => !isRemoved(s.id))
    .map((s) => ({
      ...s,
      uses: s.uses.filter((r) => !isRemoved(r.id)),
      usedBy: s.usedBy.filter((r) => !isRemoved(r.id)),
    }))

export function keptOverview(overview: Overview): Overview {
  const activeIncidents = keptIncidents(overview.activeIncidents)
  const hidden = overview.activeIncidents.length - activeIncidents.length
  const teams = overview.teams.filter((t) => !(t.serviceIds.length > 0 && t.serviceIds.every(isRemoved)))
  // The server's city and team statuses include the removed services. A team that owns one is judged by the
  // incidents that remain.
  const statuses = [
    ...teams.filter((t) => !t.serviceIds.some(isRemoved)).map((t) => t.status),
    ...activeIncidents.map((i) => (i.severity === 'critical' ? 'bad' : i.severity === 'warning' ? 'warn' : 'ok')),
  ]
  return {
    ...overview,
    // The server's city status includes the removed services.
    cityStatus: statuses.includes('bad') ? 'bad' : statuses.includes('warn') ? 'warn' : 'ok',
    activeIncidents,
    openIncidents: Math.max(0, overview.openIncidents - hidden),
    teams,
  }
}

/** Sentences are free text, so they are matched on the service id and name. */
export const keptSummary = (summary: ExecutiveSummary): ExecutiveSummary => ({
  ...summary,
  items: summary.items.filter(
    (item) => !(item.serviceId && isRemoved(item.serviceId)) && !/odeme-|Ödeme veritabanı/i.test(item.textTr),
  ),
})

export const keptFixPrs = (fixes: FixPr[]) => fixes.filter((f) => !isRemoved(f.service))

export const keptSkillCards = (cards: SkillCardSummary[]) =>
  cards
    .filter((c) => c.team !== 'odeme')
    .map((c) => ({ ...c, usedByServices: c.usedByServices.filter((s) => !isRemoved(s)) }))

export const keptTopology = (topology: Topology): Topology => ({
  nodes: topology.nodes.filter((n) => !isRemoved(n.id)),
  edges: topology.edges.filter((e) => !isRemoved(e.from) && !isRemoved(e.to)),
})
