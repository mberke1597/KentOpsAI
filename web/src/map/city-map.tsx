import { useEffect, useRef, useState } from 'react'
import * as stylex from '@stylexjs/stylex'
import { Banner } from '@astryxdesign/core/Banner'
import { Spinner } from '@astryxdesign/core/Spinner'
import { VStack } from '@astryxdesign/core/VStack'
import type { Map as MapLibreMap, GeoJSONSource, MapGeoJSONFeature, MapLayerMouseEvent } from 'maplibre-gl'
import type { MapFeature } from '../api/types'
import { mapText } from '../i18n/map'
import { cssColor } from '../lib/css-color'
import metroLines from '../data/geo/metro-lines.json'
import { basemapStyle, tilesAvailable, type MapMode } from './style'
import 'maplibre-gl/dist/maplibre-gl.css'
// MapLibre 6 ships its worker as a separate module; Vite has to bundle it and tell the library where it is.
import workerUrl from 'maplibre-gl/dist/maplibre-gl-worker.mjs?worker&url'

const styles = stylex.create({
  frame: {
    position: 'relative',
    width: '100%',
    height: '28rem',
    minHeight: '18rem',
    borderRadius: 'var(--radius-md)',
    overflow: 'hidden',
    borderWidth: '1px',
    borderStyle: 'solid',
    borderColor: 'var(--color-border)',
  },
  canvas: { position: 'absolute', inset: 0 },
  overlay: { position: 'absolute', insetInlineStart: '0.5rem', insetBlockStart: '0.5rem', zIndex: 2 },
})

type Phase = 'loading' | 'ready' | 'missing'

const SOURCE = 'kentops-places'
const LINES = 'kentops-metro-lines'
const CENTER: [number, number] = [29.0, 41.04]

let protocolReady = false

function toGeoJson(features: MapFeature[]) {
  return {
    type: 'FeatureCollection' as const,
    features: features.map((f) => ({
      type: 'Feature' as const,
      geometry: f.geometry,
      properties: { id: f.id, kind: f.properties.kind, status: f.properties.status },
    })),
  }
}

type Palette = { ok: string; warn: string; bad: string; stroke: string; text: string; halo: string; line: string; select: string }

function readPalette(): Palette {
  return {
    ok: cssColor('var(--kentops-ok)'),
    warn: cssColor('var(--kentops-warn)'),
    bad: cssColor('var(--kentops-bad-solid)'),
    stroke: cssColor('var(--kentops-on-solid)'),
    text: cssColor('var(--kentops-on-solid)'),
    halo: cssColor('var(--kentops-navy)'),
    line: cssColor('var(--kentops-series)'),
    select: cssColor('var(--kentops-navy)'),
  }
}

type Props = {
  features: MapFeature[]
  mode: MapMode
  selectedId: string | null
  onSelect: (id: string | null) => void
  /** Changes when the filtered set changes (e.g. another app tab): the map re-fits to the features. */
  fitKey: string
  showMetroLines: boolean
  children?: React.ReactNode
}

/** MapLibre GL map with the bundled Protomaps basemap; colour = live status, dense parks cluster. */
export function CityMap({ features, mode, selectedId, onSelect, fitKey, showMetroLines, children }: Props) {
  const container = useRef<HTMLElement | null>(null)
  const mapRef = useRef<MapLibreMap | null>(null)
  const [phase, setPhase] = useState<Phase>('loading')
  // Latest props for handlers that outlive a render (style reloads, click handlers).
  const live = useRef({ features, selectedId, onSelect, showMetroLines, mode })
  useEffect(() => {
    live.current = { features, selectedId, onSelect, showMetroLines, mode }
  })

  useEffect(() => {
    const controller = new AbortController()
    let map: MapLibreMap | undefined
    void (async () => {
      if (!(await tilesAvailable(controller.signal))) {
        if (!controller.signal.aborted) setPhase('missing')
        return
      }
      const [maplibre, { Protocol }] = await Promise.all([import('maplibre-gl'), import('pmtiles')])
      if (controller.signal.aborted || !container.current) return
      if (!protocolReady) {
        maplibre.setWorkerUrl(workerUrl)
        maplibre.addProtocol('pmtiles', new Protocol().tile)
        protocolReady = true
      }
      const instance = new maplibre.Map({
        container: container.current,
        style: basemapStyle(live.current.mode, window.location.origin),
        center: CENTER,
        zoom: 9.4,
        minZoom: 8,
        maxZoom: 15,
        attributionControl: { compact: true },
        cooperativeGestures: false,
      })
      map = instance
      mapRef.current = instance
      instance.addControl(new maplibre.NavigationControl({ showCompass: false }), 'top-right')

      const install = () => {
        const palette = readPalette()
        const { features: current, showMetroLines: lines } = live.current
        if (!instance.getSource(LINES)) {
          instance.addSource(LINES, { type: 'geojson', data: metroLines as never })
          instance.addLayer({
            id: LINES,
            type: 'line',
            source: LINES,
            layout: { visibility: lines ? 'visible' : 'none' },
            paint: { 'line-color': palette.line, 'line-width': 2, 'line-opacity': 0.55 },
          })
        }
        if (!instance.getSource(SOURCE)) {
          instance.addSource(SOURCE, {
            type: 'geojson',
            data: toGeoJson(current),
            cluster: true,
            clusterRadius: 38,
            clusterMaxZoom: 12,
            clusterProperties: {
              bad: ['+', ['case', ['==', ['get', 'status'], 'bad'], 1, 0]],
              warn: ['+', ['case', ['==', ['get', 'status'], 'warn'], 1, 0]],
            },
          })
          const statusColor = ['match', ['get', 'status'], 'bad', palette.bad, 'warn', palette.warn, palette.ok] as never
          instance.addLayer({
            id: 'kentops-clusters',
            type: 'circle',
            source: SOURCE,
            filter: ['has', 'point_count'],
            paint: {
              'circle-color': ['case', ['>', ['get', 'bad'], 0], palette.bad, ['>', ['get', 'warn'], 0], palette.warn, palette.ok] as never,
              'circle-radius': ['step', ['get', 'point_count'], 13, 10, 17, 50, 22, 200, 28] as never,
              'circle-stroke-width': 2,
              'circle-stroke-color': palette.stroke,
            },
          })
          instance.addLayer({
            id: 'kentops-cluster-count',
            type: 'symbol',
            source: SOURCE,
            filter: ['has', 'point_count'],
            layout: { 'text-field': ['get', 'point_count_abbreviated'], 'text-font': ['Noto Sans Medium'], 'text-size': 12 },
            paint: { 'text-color': palette.text, 'text-halo-color': palette.halo, 'text-halo-width': 1 },
          })
          instance.addLayer({
            id: 'kentops-points',
            type: 'circle',
            source: SOURCE,
            filter: ['!', ['has', 'point_count']],
            layout: { 'circle-sort-key': ['match', ['get', 'status'], 'bad', 3, 'warn', 2, 1] as never },
            paint: {
              'circle-color': statusColor,
              'circle-radius': ['match', ['get', 'kind'], 'park', 7, 'station', 6, 4] as never,
              'circle-stroke-width': 1.5,
              'circle-stroke-color': palette.stroke,
            },
          })
          instance.addLayer({
            id: 'kentops-selected',
            type: 'circle',
            source: SOURCE,
            filter: ['==', ['get', 'id'], live.current.selectedId ?? ''],
            paint: {
              'circle-color': 'rgba(0,0,0,0)',
              'circle-radius': 13,
              'circle-stroke-width': 3,
              'circle-stroke-color': palette.select,
            },
          })
        }
      }
      instance.on('style.load', install)
      instance.on('load', () => setPhase('ready'))
      instance.on('click', 'kentops-points', (event: MapLayerMouseEvent) => {
        const hit = event.features?.[0] as MapGeoJSONFeature | undefined
        live.current.onSelect(hit ? String(hit.properties.id) : null)
      })
      instance.on('click', 'kentops-clusters', (event: MapLayerMouseEvent) => {
        const hit = event.features?.[0] as MapGeoJSONFeature | undefined
        const source = instance.getSource(SOURCE) as GeoJSONSource | undefined
        if (!hit || !source) return
        void source.getClusterExpansionZoom(Number(hit.properties.cluster_id)).then((zoom) => {
          const point = hit.geometry as unknown as { coordinates: [number, number] }
          instance.easeTo({ center: point.coordinates, zoom })
        })
      })
      for (const layer of ['kentops-points', 'kentops-clusters']) {
        instance.on('mouseenter', layer, () => (instance.getCanvas().style.cursor = 'pointer'))
        instance.on('mouseleave', layer, () => (instance.getCanvas().style.cursor = ''))
      }
    })()
    return () => {
      controller.abort()
      map?.remove()
      mapRef.current = null
    }
  }, [])

  // Basemap follows the light/dark toggle; overlay layers are re-added on "style.load".
  const lastMode = useRef(mode)
  useEffect(() => {
    const map = mapRef.current
    if (!map || lastMode.current === mode) return
    lastMode.current = mode
    map.setStyle(basemapStyle(mode, window.location.origin))
  }, [mode])

  // Live status: recolour by replacing the source data.
  useEffect(() => {
    const source = mapRef.current?.getSource(SOURCE) as GeoJSONSource | undefined
    source?.setData(toGeoJson(features))
  }, [features, phase])

  useEffect(() => {
    const map = mapRef.current
    if (!map?.getLayer('kentops-selected')) return
    map.setFilter('kentops-selected', ['==', ['get', 'id'], selectedId ?? ''])
    const found = features.find((f) => f.id === selectedId)
    if (found) {
      const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
      map.easeTo({ center: found.geometry.coordinates, zoom: Math.max(map.getZoom(), 13), duration: reduce ? 0 : 500 })
    }
    // Only react to the selection itself, not to every live refresh.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selectedId, phase])

  useEffect(() => {
    const map = mapRef.current
    if (map?.getLayer(LINES)) map.setLayoutProperty(LINES, 'visibility', showMetroLines ? 'visible' : 'none')
  }, [showMetroLines, phase])

  // Re-fit when the filter changes (another app tab), not on every live update.
  useEffect(() => {
    const map = mapRef.current
    if (!map || phase !== 'ready' || features.length === 0) return
    const lngs = features.map((f) => f.geometry.coordinates[0])
    const lats = features.map((f) => f.geometry.coordinates[1])
    const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
    map.fitBounds(
      [
        [Math.min(...lngs), Math.min(...lats)],
        [Math.max(...lngs), Math.max(...lats)],
      ],
      { padding: 48, maxZoom: 13, duration: reduce ? 0 : 600 },
    )
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [fitKey, phase])

  if (phase === 'missing') {
    return (
      <VStack gap={3}>
        <Banner status="warning" title={mapText.fallbackTitle} description={mapText.fallbackBody} />
        {children}
      </VStack>
    )
  }
  return (
    <VStack xstyle={styles.frame}>
      <VStack
        ref={container as never}
        xstyle={styles.canvas}
        role="region"
        aria-label={mapText.mapLabel}
        aria-describedby="harita-ipucu"
      />
      {phase === 'loading' ? <Spinner label={mapText.loading} /> : null}
      {children ? <VStack xstyle={styles.overlay}>{children}</VStack> : null}
    </VStack>
  )
}
