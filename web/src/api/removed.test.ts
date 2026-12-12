import { describe, expect, it } from 'vitest'
import { incidentSummaries, overview, services, summary, topology } from '../mocks/data'
import { keptIncidents, keptOverview, keptServices, keptSummary, keptTopology } from './removed'

describe('removed Ödeme application', () => {
  it('leaves no trace in what the components receive', () => {
    const body = JSON.stringify([
      keptServices(services),
      keptIncidents(incidentSummaries),
      keptOverview(overview).activeIncidents,
      keptSummary(summary).items.map((i) => i.serviceId),
      keptTopology(topology),
    ])
    expect(body).not.toMatch(/"odeme-/)
  })

  it('lowers the open incident count by what it hides', () => {
    expect(keptOverview(overview).openIncidents).toBe(keptIncidents(overview.activeIncidents).length)
  })

  it('does not stay red because of a team that also owns removed services', () => {
    const team = { id: 'odeme', displayName: 'Ödeme Ekibi', status: 'bad' as const, openIncidents: 1, serviceIds: ['odeme-api', 'ispark-payment-service'] }
    expect(keptOverview({ ...overview, cityStatus: 'bad', activeIncidents: [], teams: [team] }).cityStatus).toBe('ok')
  })
})
