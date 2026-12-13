import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen } from '@testing-library/react'
import { HttpResponse, http } from 'msw'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { ThemeModeProvider } from '../components/theme-mode'
import { topology } from '../mocks/data'
import { server } from '../mocks/server'
import { DependencyGraph } from './dependency-graph'
import { blastRadius, layoutGraph } from './graph-layout'
import { MapPanel } from './map-panel'

const constructed = vi.hoisted(() => ({ styles: [] as unknown[] }))

// MapLibre needs WebGL; jsdom has none, so replace it with an inert stand-in.
vi.mock('maplibre-gl', () => {
  class FakeMap {
    constructor(options: { style: unknown }) {
      constructed.styles.push(options.style)
    }
    on(event: string, ...rest: unknown[]) {
      const handler = rest[rest.length - 1] as () => void
      if (event === 'load') queueMicrotask(handler)
      return this
    }
    addControl() {}
    fitBounds() {}
    easeTo() {}
    getZoom() {
      return 10
    }
    setFilter() {}
    setStyle() {}
    setLayoutProperty() {}
    getSource() {
      return undefined
    }
    getLayer() {
      return undefined
    }
    getCanvas() {
      return { style: {} }
    }
    remove() {}
  }
  class NavigationControl {}
  return { Map: FakeMap, NavigationControl, addProtocol: () => undefined, setWorkerUrl: () => undefined }
})
vi.mock('pmtiles', () => ({ Protocol: class { tile = () => undefined } }))
vi.mock('maplibre-gl/dist/maplibre-gl.css', () => ({}))

beforeAll(() => server.listen({ onUnhandledFrame: 'bypass' }))
afterEach(() => {
  server.resetHandlers()
  constructed.styles.length = 0
})
afterAll(() => server.close())

const tiles = (present: boolean) =>
  http.get('/map/istanbul.pmtiles', () =>
    present
      ? new HttpResponse(new TextEncoder().encode('PMTiles\u0003'), { status: 206 })
      : new HttpResponse('<!doctype html>', { status: 200, headers: { 'content-type': 'text/html' } }),
  )

function renderUi(ui: React.ReactNode) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <ThemeModeProvider>
        <MemoryRouter>{ui}</MemoryRouter>
      </ThemeModeProvider>
    </QueryClientProvider>,
  )
}

describe('MapPanel', () => {
  it('shows a Turkish fallback and still lists affected locations when the tile file is missing', async () => {
    server.use(tiles(false))
    renderUi(<MapPanel />)
    expect(await screen.findByText('Harita verisi bulunamadı')).toBeInTheDocument()
    expect((await screen.findAllByText(/Otopark/)).length).toBeGreaterThan(0)
    expect(constructed.styles).toHaveLength(0)
  })

  it('builds the map from same-origin resources only and opens a popup from the list', async () => {
    server.use(tiles(true))
    renderUi(<MapPanel appId="ispark" />)
    const first = (await screen.findAllByLabelText(/konumunu haritada göster/, undefined, { timeout: 8000 }))[0]!
    expect(constructed.styles).toHaveLength(1)
    const style = JSON.stringify(constructed.styles[0])
    expect(style).not.toMatch(/https?:\/\/(?!localhost)/)
    expect(style).toContain('/map/fonts/')
    expect(style).toContain('pmtiles://')
    fireEvent.click(first)
    expect(await screen.findByRole('dialog')).toBeInTheDocument()
    expect(screen.getByText('İSPARK sekmesine git')).toBeInTheDocument()
  })
})

describe('dependency graph', () => {
  it('computes the blast radius as the transitive users of failing services', () => {
    const blast = blastRadius(topology.edges, new Set(['odeme-db']))
    expect(blast.has('odeme-api')).toBe(true)
    expect(blast.has('odeme-db')).toBe(false)
  })

  it('highlights the failing service and the services that use it', () => {
    const layout = layoutGraph(topology, ['odeme-api'], ['odeme-api'])
    expect(layout.nodes.find((n) => n.id === 'odeme-api')?.role).toBe('failing')
    expect(layout.nodes.some((n) => n.role === 'blast')).toBe(true)
  })

  it('renders keyboard-focusable nodes', async () => {
    renderUi(<DependencyGraph focusIds={['istanbulkart-wallet-service']} failingIds={['istanbulkart-wallet-service']} />)
    const links = await screen.findAllByRole('link', { name: /Uygulama sekmesini aç/ })
    expect(links.length).toBeGreaterThan(0)
    expect(links[0]).toHaveAttribute('tabindex', '0')
  })
})
