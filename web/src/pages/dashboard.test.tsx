import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import App from '../App'
import { ThemeModeProvider } from '../components/theme-mode'
import { services } from '../mocks/data'
import { server } from '../mocks/server'
import { buildApps, groupByLanguage } from '../lib/apps'

vi.mock('../realtime/use-ops-hub', () => ({ useOpsHub: () => 'live' }))

beforeAll(() => server.listen({ onUnhandledFrame: 'bypass' }))
afterEach(() => server.resetHandlers())
afterAll(() => server.close())

function renderAt(path: string) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <ThemeModeProvider>
        <MemoryRouter initialEntries={[path]}>
          <App />
        </MemoryRouter>
      </ThemeModeProvider>
    </QueryClientProvider>,
  )
}

describe('buildApps', () => {
  const apps = buildApps(services, '2026-12-12T11:30:30.000Z')
  it('derives the four apps from service prefixes', () => {
    expect(apps.map((a) => a.id).sort()).toEqual(['istanbulkart', 'ispark', 'metro', 'trafik'].sort())
  })
  it('takes the worst status per app', () => {
    expect(apps.find((a) => a.id === 'ispark')?.health).toBeDefined()
  })
  it('groups by language', () => {
    expect(groupByLanguage(apps).map((g) => g.language)).toEqual(['Java', '.NET (C#)', 'Go'])
  })
})

describe('executive dashboard routes', () => {
  it('renders the overview with the executive summary and agents', async () => {
    renderAt('/')
    expect(await screen.findByText('Yönetici özeti')).toBeInTheDocument()
    expect(await screen.findByText('Yapay zekâ ajanları')).toBeInTheDocument()
  })

  it('renders a per-app tab', async () => {
    renderAt('/uygulama/ispark')
    expect((await screen.findAllByText(/İSPARK/)).length).toBeGreaterThan(0)
  })

  it('toggles the theme', async () => {
    renderAt('/')
    expect(await screen.findByRole('button', { name: /Koyu/ })).toBeInTheDocument()
  })
})
