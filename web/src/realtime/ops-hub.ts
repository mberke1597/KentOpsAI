import { HubConnectionBuilder, type HubConnection } from '@microsoft/signalr'
import type { QueryClient } from '@tanstack/react-query'

// SignalR hub exposed by the BFF (contracts/bff-api.openapi.yaml). Relative URL, same host.
export const OPS_HUB_PATH = '/bff/hubs/ops'
// Server-to-client method; its single argument is the incident-event.v1 stream envelope.
export const INCIDENT_EVENT_METHOD = 'incidentEvent'
// v1 typed incident methods (sent together with incidentEvent) and the generic resource invalidation.
export const TYPED_INCIDENT_METHODS = [
  'incidentCreated',
  'incidentUpdated',
  'analysisReady',
  'suggestionReady',
  'fixPrOpened',
  'fixPrMerged',
  'syncCompleted',
  'incidentResolved',
  'skillCardDrafted',
  'skillCardApproved',
] as const
export const RESOURCE_CHANGED_METHOD = 'resourceChanged'

export type LiveState = 'connecting' | 'live' | 'offline'

export interface IncidentEventEnvelope {
  schema: string
  id: string
  ts: string
  type: string
  payload: {
    incidentId?: string
    [key: string]: unknown
  }
}

export const incidentsQueryKey = ['incidents'] as const
export const incidentQueryKey = (id: string) => ['incident', id] as const

/** Refetches the incident list and, when known, the selected incident. */
export function invalidateIncidentQueries(queryClient: QueryClient, incidentId?: string): void {
  void queryClient.invalidateQueries({ queryKey: incidentsQueryKey })
  // Dashboard numbers (summary, app cards, fixes) depend on incidents too.
  void queryClient.invalidateQueries({ queryKey: ['dash'] })
  if (incidentId) {
    void queryClient.invalidateQueries({ queryKey: incidentQueryKey(incidentId) })
  }
}

export function createOpsHub(): HubConnection {
  return new HubConnectionBuilder().withUrl(OPS_HUB_PATH).withAutomaticReconnect().build()
}

/**
 * Starts the hub, maps incident events to query invalidation and reports the connection state.
 * Returns a dispose function that stops the connection.
 */
export function connectOpsHub(
  queryClient: QueryClient,
  onState: (state: LiveState) => void,
  hub: HubConnection = createOpsHub(),
): () => void {
  let disposed = false

  hub.on(INCIDENT_EVENT_METHOD, (envelope: IncidentEventEnvelope) => {
    invalidateIncidentQueries(queryClient, envelope?.payload?.incidentId)
  })
  // incidentEvent already covers every incident type; the typed methods are for finer clients,
  // but invalidating twice is harmless (react-query dedupes), so listen to both.
  for (const method of TYPED_INCIDENT_METHODS) {
    hub.on(method, (envelope: IncidentEventEnvelope) => {
      invalidateIncidentQueries(queryClient, envelope?.payload?.incidentId)
    })
  }
  // ops-event.v1: { resource, reason?, updatedAt } -> refetch the matching REST resource.
  hub.on(RESOURCE_CHANGED_METHOD, (envelope: { payload?: { resource?: string } }) => {
    const resource = envelope?.payload?.resource
    if (resource) void queryClient.invalidateQueries({ queryKey: ['dash', resource] })
    // Location colours follow service/incident status.
    if (['services', 'incidents', 'overview', 'map'].includes(resource ?? '')) {
      void queryClient.invalidateQueries({ queryKey: ['dash', 'map'] })
    }
  })
  hub.onreconnecting(() => {
    if (!disposed) onState('connecting')
  })
  hub.onreconnected(() => {
    if (disposed) return
    onState('live')
    // Events sent while the socket was down are gone, so refetch everything.
    invalidateIncidentQueries(queryClient)
  })
  hub.onclose(() => {
    if (!disposed) onState('offline')
  })

  onState('connecting')
  hub
    .start()
    .then(() => {
      if (!disposed) onState('live')
    })
    .catch(() => {
      if (!disposed) onState('offline')
    })

  return () => {
    disposed = true
    Promise.resolve(hub.stop()).catch(() => undefined)
  }
}
