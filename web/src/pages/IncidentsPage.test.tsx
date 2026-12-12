import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import App from '../App'
import type { IncidentDetail, IncidentSummary } from '../api/types'

vi.mock('../realtime/use-ops-hub', () => ({ useOpsHub: () => 'live' }))

const open: IncidentSummary = {
  id: '3f1c2a4e-1111-4222-8333-444455556666',
  number: 42,
  status: 'open',
  title: 'Cüzdan servisinde bağlantı sızıntısı',
  team: 'ulasim',
  services: ['istanbulkart-wallet-service'],
  severity: 'critical',
  createdAt: '2026-12-12T10:00:00Z',
  updatedAt: '2026-12-12T10:05:00Z',
  latestAnalysis: {
    id: 'a1',
    hypothesis: 'Bağlantı havuzu sızıntısı',
    plainSummaryTr: 'Yeni sürümle birlikte veritabanı bağlantıları kapatılmıyor.',
    confidence: 0.87,
    needsReview: true,
    model: 'qwen2.5:3b',
    createdAt: '2026-12-12T10:04:00Z',
  },
}

const analyzing: IncidentSummary = {
  ...open,
  id: '7d9e0b11-2222-4333-8444-555566667777',
  number: 41,
  status: 'analyzing',
  title: 'Otopark sensörü hatası',
  team: 'otopark',
  severity: 'warning',
  createdAt: '2026-12-11T10:00:00Z',
  latestAnalysis: null,
}

const resolved: IncidentSummary = {
  ...open,
  id: '00000000-3333-4444-8555-666677778888',
  number: 40,
  status: 'resolved',
  title: 'Eski çözülmüş olay',
}

const openDetail: IncidentDetail = {
  ...open,
  alerts: [
    {
      alertId: 'b1',
      alertname: 'OdemeDbBaglantiSayisiYuksek',
      service: 'istanbulkart-wallet-service',
      severity: 'critical',
      status: 'firing',
      startsAt: '2026-12-12T09:58:00Z',
      summary: null,
    },
  ],
}

function jsonResponse(body: unknown, status = 200) {
  return { ok: status >= 200 && status < 300, status, json: async () => body }
}

function stubApi(routes: { list: unknown; detail?: unknown; detailStatus?: number; listStatus?: number }) {
  const fetchMock = vi.fn(async (url: string) => {
    if (url === '/bff/incidents') return jsonResponse(routes.list, routes.listStatus ?? 200)
    if (url === `/bff/incidents/${open.id}`) return jsonResponse(routes.detail, routes.detailStatus ?? 200)
    return jsonResponse({}, 404)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function renderAt(path: string) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[path]}>
        <App />
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('IncidentsPage', () => {
  it('lists open incidents newest first and hides resolved ones', async () => {
    stubApi({ list: [resolved, analyzing, open] })
    renderAt('/incidents')

    expect(await screen.findByText(open.title)).toBeInTheDocument()
    expect(screen.getByText(analyzing.title)).toBeInTheDocument()
    expect(screen.queryByText(resolved.title)).not.toBeInTheDocument()

    const titles = screen.getAllByText(/Cüzdan servisinde|Otopark sensörü/).map((node) => node.textContent)
    expect(titles).toEqual([open.title, analyzing.title])
    expect(screen.getByText('INC-0042')).toBeInTheDocument()
    expect(screen.getByText('Canlı')).toBeInTheDocument()
  })

  it('shows the Turkish summary, confidence percent and needsReview indicator for the selected incident', async () => {
    stubApi({ list: [open], detail: openDetail })
    renderAt('/incidents')

    fireEvent.click(await screen.findByText(open.title))

    expect(await screen.findByText(openDetail.latestAnalysis!.plainSummaryTr)).toBeInTheDocument()
    expect(screen.getByText('Güven: 87%')).toBeInTheDocument()
    expect(screen.getByText('İnceleme gerekli')).toBeInTheDocument()
    expect(screen.getByText('qwen2.5:3b', { exact: false })).toBeInTheDocument()
    expect(screen.getByText('OdemeDbBaglantiSayisiYuksek')).toBeInTheDocument()
  })

  it('opens an incident directly from its URL', async () => {
    stubApi({ list: [open], detail: openDetail })
    renderAt(`/incidents/${open.id}`)

    expect(await screen.findByText(openDetail.latestAnalysis!.plainSummaryTr)).toBeInTheDocument()
  })

  it('shows the empty state when there are no open incidents', async () => {
    stubApi({ list: [resolved] })
    renderAt('/incidents')

    expect(await screen.findByText('Açık olay yok')).toBeInTheDocument()
  })

  it('shows an error state with a retry action when the list fails', async () => {
    stubApi({ list: { message: 'boom' }, listStatus: 500 })
    renderAt('/incidents')

    expect(await screen.findByText('Olaylar yüklenemedi.')).toBeInTheDocument()
    expect(screen.getByText('Yeniden dene')).toBeInTheDocument()
  })
})
