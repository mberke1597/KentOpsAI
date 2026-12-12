import { beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient } from '@tanstack/react-query'
import { connectOpsHub, createOpsHub, type IncidentEventEnvelope, type LiveState } from './ops-hub'

const fakeHub = vi.hoisted(() => ({
  withUrl: vi.fn(),
  withAutomaticReconnect: vi.fn(),
  on: vi.fn(),
  onreconnecting: vi.fn(),
  onreconnected: vi.fn(),
  onclose: vi.fn(),
  start: vi.fn(),
  stop: vi.fn(),
}))

vi.mock('@microsoft/signalr', () => {
  class HubConnectionBuilder {
    withUrl(url: string) {
      fakeHub.withUrl(url)
      return this
    }
    withAutomaticReconnect() {
      fakeHub.withAutomaticReconnect()
      return this
    }
    build() {
      return fakeHub
    }
  }
  return { HubConnectionBuilder }
})

const incidentId = '3f1c2a4e-1111-4222-8333-444455556666'

const envelope: IncidentEventEnvelope = {
  schema: 'kentops.incident-event.v1',
  id: '9b2d1f00-aaaa-4bbb-8ccc-ddddeeeeffff',
  ts: '2026-12-12T10:05:00Z',
  type: 'incident.updated',
  payload: { incidentId, number: 42, status: 'analyzing' },
}

function handlerFor(method: string): (...args: unknown[]) => void {
  const call = fakeHub.on.mock.calls.find(([name]) => name === method)
  if (!call) throw new Error(`no handler registered for ${method}`)
  return call[1] as (...args: unknown[]) => void
}

function callbackFor(mock: ReturnType<typeof vi.fn>): () => void {
  return mock.mock.calls[0][0] as () => void
}

describe('ops hub', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    fakeHub.start.mockResolvedValue(undefined)
    fakeHub.stop.mockResolvedValue(undefined)
  })

  it('builds the connection on /bff/hubs/ops with automatic reconnect', () => {
    createOpsHub()

    expect(fakeHub.withUrl).toHaveBeenCalledWith('/bff/hubs/ops')
    expect(fakeHub.withAutomaticReconnect).toHaveBeenCalledTimes(1)
  })

  it('invalidates the incident list and the selected incident on incidentEvent', () => {
    const queryClient = new QueryClient()
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries').mockResolvedValue(undefined)
    connectOpsHub(queryClient, vi.fn(), fakeHub as never)

    handlerFor('incidentEvent')(envelope)

    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['incidents'] })
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['incident', incidentId] })
  })

  it('refetches the whole list after a reconnect and reports the live state', async () => {
    const queryClient = new QueryClient()
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries').mockResolvedValue(undefined)
    const states: LiveState[] = []
    connectOpsHub(queryClient, (state) => states.push(state), fakeHub as never)
    await vi.waitFor(() => expect(states).toContain('live'))

    callbackFor(fakeHub.onreconnected)()

    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['incidents'] })
    expect(states.at(-1)).toBe('live')
  })

  it('reports offline when the initial connection fails', async () => {
    fakeHub.start.mockRejectedValue(new Error('no server'))
    const states: LiveState[] = []
    connectOpsHub(new QueryClient(), (state) => states.push(state), fakeHub as never)

    await vi.waitFor(() => expect(states).toContain('offline'))
    expect(states[0]).toBe('connecting')
  })

  it('stops the connection on dispose and ignores later state changes', async () => {
    const states: LiveState[] = []
    const dispose = connectOpsHub(new QueryClient(), (state) => states.push(state), fakeHub as never)
    await vi.waitFor(() => expect(states).toContain('live'))
    const before = states.length

    dispose()
    callbackFor(fakeHub.onclose)()

    expect(fakeHub.stop).toHaveBeenCalledTimes(1)
    expect(states.length).toBe(before)
  })
})
