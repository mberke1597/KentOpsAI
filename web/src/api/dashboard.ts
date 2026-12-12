import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { buildApps, type AppView } from '../lib/apps'
import { getJson, listIncidents } from './client'
import type {
  AgentStatus,
  AiUsage,
  AlarmStats,
  ExecutiveSummary,
  FixPr,
  IncidentSummary,
  Kpis,
  MapFeatureCollection,
  Topology,
  Overview,
  ServiceOverview,
  SkillCardSummary,
} from './types'

// Executive dashboard endpoints under /bff (contract v1; MSW mocks in `npm run dev`).
// Query keys are ['dash', <resource>]; the SignalR `resourceChanged` event invalidates by resource.
export const dashKey = 'dash'

/** `resourceChanged.resource` values from the contract mapped to the query key they refresh. */
export const resourceKey = (resource: string) => [dashKey, resource] as const

const get =
  <T>(path: string) =>
  (signal?: AbortSignal) =>
    getJson(path, signal) as Promise<T>

export const dashApi = {
  overview: get<Overview>('/bff/overview'),
  summary: get<ExecutiveSummary>('/bff/summary'),
  services: get<ServiceOverview[]>('/bff/services'),
  fixPrs: get<FixPr[]>('/bff/fix-prs'),
  skillCards: get<SkillCardSummary[]>('/bff/skill-cards'),
  agents: get<AgentStatus[]>('/bff/agents'),
  kpis: get<Kpis>('/bff/stats/kpis?weeks=8'),
  alarms: get<AlarmStats>('/bff/stats/alarms?weeks=8'),
  aiUsage: get<AiUsage>('/bff/stats/ai-usage?range=30d'),
  mapFeatures: get<MapFeatureCollection>('/bff/map/features'),
  topology: get<Topology>('/bff/services/topology'),
}

export const useOverview = () =>
  useQuery({ queryKey: resourceKey('overview'), queryFn: ({ signal }) => dashApi.overview(signal) })
export const useSummary = () =>
  useQuery({ queryKey: resourceKey('summary'), queryFn: ({ signal }) => dashApi.summary(signal) })
export const useServices = () =>
  useQuery({ queryKey: resourceKey('services'), queryFn: ({ signal }) => dashApi.services(signal) })
export const useFixPrs = () => useQuery({ queryKey: resourceKey('fix-prs'), queryFn: ({ signal }) => dashApi.fixPrs(signal) })
export const useSkillCards = () =>
  useQuery({ queryKey: resourceKey('skill-cards'), queryFn: ({ signal }) => dashApi.skillCards(signal) })
export const useAgents = () =>
  useQuery({ queryKey: resourceKey('agents'), queryFn: ({ signal }) => dashApi.agents(signal) })
export const useKpis = () => useQuery({ queryKey: resourceKey('kpis'), queryFn: ({ signal }) => dashApi.kpis(signal) })
export const useAlarmStats = () =>
  useQuery({ queryKey: resourceKey('alarms'), queryFn: ({ signal }) => dashApi.alarms(signal) })
export const useAiUsage = () =>
  useQuery({ queryKey: resourceKey('ai-usage'), queryFn: ({ signal }) => dashApi.aiUsage(signal) })

/** Minimal query shape shared by useQuery results and the derived app list. */
export interface QueryLike<T> {
  isPending: boolean
  isError: boolean
  data: T | undefined
  refetch: () => unknown
}

/** Apps (UI grouping of services) with their aggregated numbers. */
export function useApps(): QueryLike<AppView[]> {
  const services = useServices()
  const overview = useOverview()
  const data = useMemo(
    () => (services.data && overview.data ? buildApps(services.data, overview.data.generatedAt) : undefined),
    [services.data, overview.data],
  )
  return {
    data,
    isPending: services.isPending || overview.isPending,
    isError: services.isError || overview.isError,
    refetch: () => Promise.all([services.refetch(), overview.refetch()]),
  }
}

/** Open (not resolved) incidents; shares its key with the operator page, so hub events refresh both. */
export const useOpenIncidents = () =>
  useQuery({
    queryKey: ['incidents'],
    queryFn: ({ signal }) => listIncidents(signal),
    select: (list: IncidentSummary[]) => list.filter((incident) => incident.status !== 'resolved'),
  })

/** ISO timestamp of "now", fixed at first render (fallback while the server's own time is loading). */
export function useFallbackNow(): string {
  return useState(() => new Date().toISOString())[0]
}
export const useMapFeatures = () =>
  useQuery({ queryKey: resourceKey('map'), queryFn: ({ signal }) => dashApi.mapFeatures(signal) })
export const useTopology = () =>
  useQuery({ queryKey: resourceKey('topology'), queryFn: ({ signal }) => dashApi.topology(signal) })
