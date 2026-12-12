import { layers, namedFlavor } from '@protomaps/basemaps'
import type { StyleSpecification } from 'maplibre-gl'

/** Everything the map needs is served from this origin under /map/ (see web/scripts/fetch-map.ps1). */
export const PMTILES_PATH = '/map/istanbul.pmtiles'

export type MapMode = 'light' | 'dark'

/** Protomaps basemap pointing at the bundled Istanbul extract, local glyphs and local sprites. */
export function basemapStyle(mode: MapMode, origin: string): StyleSpecification {
  return {
    version: 8,
    glyphs: `${origin}/map/fonts/{fontstack}/{range}.pbf`,
    sprite: `${origin}/map/sprites/v4/${mode}`,
    sources: {
      protomaps: {
        type: 'vector',
        url: `pmtiles://${origin}${PMTILES_PATH}`,
        attribution: '© OpenStreetMap, Protomaps',
      },
    },
    layers: layers('protomaps', namedFlavor(mode), { lang: 'tr' }),
  }
}

/** True when the offline tile file exists. The SPA fallback would answer 200 with HTML, so check the magic bytes. */
export async function tilesAvailable(signal?: AbortSignal): Promise<boolean> {
  try {
    const response = await fetch(PMTILES_PATH, { headers: { Range: 'bytes=0-6' }, signal })
    if (!response.ok) return false
    const bytes = new Uint8Array(await response.arrayBuffer()).slice(0, 7)
    return new TextDecoder().decode(bytes) === 'PMTiles'
  } catch {
    return false
  }
}
