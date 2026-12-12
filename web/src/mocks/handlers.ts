import { HttpResponse, http } from 'msw'
import {
  agents,
  aiUsage,
  alarmStats,
  fixPrs,
  incidentSummaries,
  incidents,
  kpis,
  overview,
  services,
  skillCards,
  summary,
  teams,
  topology,
} from './data'
import { mapFeatures } from './map-features'

const notFound = () => HttpResponse.json({ title: 'Not Found', status: 404 }, { status: 404 })

// One handler per BFF contract v1 endpoint the web app can use (bff-api.openapi.yaml 1.0.0),
// so `npm run dev` works without the backend. Most are `x-status: planned` in the contract.
export const handlers = [
  http.get('/bff/map/features', () => HttpResponse.json(mapFeatures)),
  http.get('/bff/overview', () => HttpResponse.json(overview)),
  http.get('/bff/summary', () => HttpResponse.json(summary)),
  http.get('/bff/services', () => HttpResponse.json(services)),
  http.get('/bff/services/topology', () => HttpResponse.json(topology)),
  http.get('/bff/services/:id', ({ params }) => {
    const service = services.find((s) => s.id === params.id)
    if (!service) return notFound()
    const own = incidentSummaries.filter((i) => i.services.includes(service.id))
    return HttpResponse.json({ ...service, incidents: own, fixPrs: fixPrs.filter((p) => p.service === service.id) })
  }),
  http.get('/bff/teams', () => HttpResponse.json(teams)),
  http.get('/bff/incidents', ({ request }) => {
    const status = new URL(request.url).searchParams.get('status')
    return HttpResponse.json(status ? incidentSummaries.filter((i) => i.status === status) : incidentSummaries)
  }),
  http.get('/bff/incidents/:id', ({ params }) => {
    const found = incidents.find((i) => i.id === params.id)
    return found ? HttpResponse.json(found) : notFound()
  }),
  http.get('/bff/fix-prs', ({ request }) => {
    const state = new URL(request.url).searchParams.get('state')
    return HttpResponse.json(state ? fixPrs.filter((p) => p.state === state) : fixPrs)
  }),
  http.get('/bff/skill-cards', () => HttpResponse.json(skillCards)),
  http.get('/bff/agents', () => HttpResponse.json(agents)),
  http.get('/bff/stats/kpis', () => HttpResponse.json(kpis)),
  http.get('/bff/stats/alarms', () => HttpResponse.json(alarmStats)),
  http.get('/bff/stats/ai-usage', ({ request }) => {
    const range = new URL(request.url).searchParams.get('range') ?? aiUsage.range
    return HttpResponse.json({ ...aiUsage, range })
  }),
]
