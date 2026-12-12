import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, getIncident, listIncidents } from './client'

function jsonResponse(body: unknown, status = 200) {
  return { ok: status >= 200 && status < 300, status, json: async () => body }
}

const summary = {
  id: '3f1c2a4e-1111-4222-8333-444455556666',
  number: 42,
  status: 'open',
  title: 'Cüzdan servisinde bağlantı sızıntısı',
  team: 'ulasim',
  services: ['istanbulkart-wallet-service'],
  severity: 'critical',
  createdAt: '2026-12-12T10:00:00Z',
  updatedAt: '2026-12-12T10:05:00Z',
  latestAnalysis: null,
}

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('api client', () => {
  it('lists incidents from the relative /bff/incidents path', async () => {
    const fetchMock = vi.fn(async () => jsonResponse([summary]))
    vi.stubGlobal('fetch', fetchMock)

    const incidents = await listIncidents()

    expect(fetchMock).toHaveBeenCalledWith('/bff/incidents', expect.objectContaining({ signal: undefined }))
    expect(incidents).toEqual([summary])
  })

  it('rejects a list response that does not match the contract', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse([{ id: 'x', number: 'not-a-number' }])))

    await expect(listIncidents()).rejects.toBeInstanceOf(ApiError)
  })

  it('throws ApiError with the HTTP status on failure', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse({}, 500)))

    await expect(listIncidents()).rejects.toMatchObject({ status: 500 })
  })

  it('fetches one incident by id and checks the detail shape', async () => {
    const detail = { ...summary, alerts: [] }
    const fetchMock = vi.fn(async () => jsonResponse(detail))
    vi.stubGlobal('fetch', fetchMock)

    const result = await getIncident(summary.id)

    expect(fetchMock).toHaveBeenCalledWith(`/bff/incidents/${summary.id}`, expect.anything())
    expect(result.alerts).toEqual([])
  })

  it('reports 404 for an unknown incident', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse({}, 404)))

    await expect(getIncident('missing')).rejects.toMatchObject({ status: 404 })
  })
})
