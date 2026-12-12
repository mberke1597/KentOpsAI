import { useMemo, useState } from 'react'
import * as stylex from '@stylexjs/stylex'
import { Button } from '@astryxdesign/core/Button'
import { Card } from '@astryxdesign/core/Card'
import { HStack } from '@astryxdesign/core/HStack'
import { List, ListItem } from '@astryxdesign/core/List'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { useMapFeatures } from '../api/dashboard'
import type { MapFeature, ServiceStatus } from '../api/types'
import { HealthLabel } from '../components/health-label'
import { Panel } from '../components/panel'
import { QueryBoundary } from '../components/query-boundary'
import { mapText } from '../i18n/map'
import { appConfig, appOfService, type AppId } from '../lib/apps'
import { CityMap } from './city-map'
import { useMapMode } from './use-map-mode'

const styles = stylex.create({
  layout: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 22rem), 1fr))',
    gap: 'var(--spacing-4)',
    alignItems: 'start',
  },
  side: { minWidth: 0 },
  popup: { maxWidth: '18rem', padding: 'var(--spacing-3)' },
})

const statusVariant = { ok: 'success', warn: 'warning', bad: 'error' } as const satisfies Record<
  ServiceStatus,
  'success' | 'warning' | 'error'
>
const rank: Record<ServiceStatus, number> = { bad: 0, warn: 1, ok: 2 }
const MAX_LISTED = 8

function Legend() {
  return (
    <HStack gap={4} wrap="wrap" align="center" role="group" aria-label={mapText.legendTitle}>
      {(['ok', 'warn', 'bad'] as const).map((status) => (
        <HStack key={status} gap={1} align="center">
          <StatusDot variant={statusVariant[status]} label={mapText.status[status]} />
          <Text type="supporting">{mapText.status[status]}</Text>
        </HStack>
      ))}
      <Text type="supporting">{mapText.cluster}</Text>
    </HStack>
  )
}

function Popup({ feature, onClose }: { feature: MapFeature; onClose: () => void }) {
  const appId = appOfService(feature.properties.serviceId)
  return (
    <Card padding={0} xstyle={styles.popup} role="dialog" aria-label={feature.properties.name}>
      <VStack gap={2}>
        <Text weight="medium">{feature.properties.name}</Text>
        <Text type="supporting">
          {mapText.kinds[feature.properties.kind]}
          {feature.properties.detail ? ` · ${feature.properties.detail}` : ''}
        </Text>
        <HealthLabel health={feature.properties.status} label={mapText.status[feature.properties.status]} />
        <Text type="supporting">{mapText.service(feature.properties.serviceId)}</Text>
        {feature.properties.incidentIds.length === 0 ? (
          <Text type="supporting">{mapText.noIncident}</Text>
        ) : (
          <HStack gap={2} wrap="wrap">
            {feature.properties.incidentIds.map((id) => (
              <Button key={id} size="sm" label={mapText.openIncident(id.slice(-2))} href={`/incidents/${id}`} />
            ))}
          </HStack>
        )}
        <HStack gap={2} wrap="wrap">
          {appId ? <Button size="sm" label={mapText.openApp(appConfig[appId].name)} href={`/uygulama/${appId}`} /> : null}
          <Button size="sm" label={mapText.close} onClick={onClose} />
        </HStack>
      </VStack>
    </Card>
  )
}

/** Keyboard-friendly list of the locations that currently need attention (the map's text alternative). */
function AffectedList({ features, onSelect }: { features: MapFeature[]; onSelect: (id: string) => void }) {
  const affected = features.filter((f) => f.properties.status !== 'ok').sort((a, b) => rank[a.properties.status] - rank[b.properties.status])
  return (
    <VStack gap={2} xstyle={styles.side}>
      <Text weight="medium">{mapText.affectedTitle}</Text>
      {affected.length === 0 ? (
        <Text type="supporting">{mapText.noneAffected}</Text>
      ) : (
        <List hasDividers>
          {affected.slice(0, MAX_LISTED).map((feature) => (
            <ListItem
              key={feature.id}
              itemKey={feature.id}
              startContent={<StatusDot variant={statusVariant[feature.properties.status]} label={mapText.status[feature.properties.status]} />}
              label={feature.properties.name}
              description={<Text type="supporting">{`${mapText.kinds[feature.properties.kind]} · ${mapText.status[feature.properties.status]}`}</Text>}
              onClick={() => onSelect(feature.id)}
              aria-label={mapText.show(feature.properties.name)}
            />
          ))}
        </List>
      )}
      {affected.length > MAX_LISTED ? <Text type="supporting">{mapText.moreAffected(affected.length - MAX_LISTED)}</Text> : null}
      <Text type="supporting" id="harita-ipucu">
        {mapText.legendHint}
      </Text>
      <Text type="supporting">{mapText.attribution}</Text>
    </VStack>
  )
}

/** City map panel. On an app tab pass `appId` to show only that app's locations. */
export function MapPanel({ appId }: { appId?: AppId }) {
  const query = useMapFeatures()
  const mode = useMapMode()
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const title = appId ? mapText.appTitle(appConfig[appId].name) : mapText.title
  const all = query.data?.features
  const features = useMemo(
    () => (all ? all.filter((f) => !appId || appOfService(f.properties.serviceId) === appId) : []),
    [all, appId],
  )
  const selected = features.find((f) => f.id === selectedId) ?? null
  const hasMetro = features.some((f) => f.properties.kind === 'station')
  // An app with no known locations (e.g. Odeme) shows no map at all.
  if (query.data && features.length === 0 && appId) return null
  return (
    <Panel id="harita" title={title} note={mapText.note} endContent={<Text type="supporting">{mapText.count(features.length)}</Text>}>
      <QueryBoundary query={query}>
        {() => (
          <VStack gap={3}>
            <Legend />
            <VStack xstyle={styles.layout}>
              <CityMap
                features={features}
                mode={mode}
                selectedId={selected?.id ?? null}
                onSelect={setSelectedId}
                fitKey={appId ?? 'tum'}
                showMetroLines={hasMetro}
              >
                {selected ? <Popup feature={selected} onClose={() => setSelectedId(null)} /> : null}
              </CityMap>
              <AffectedList features={features} onSelect={setSelectedId} />
            </VStack>
          </VStack>
        )}
      </QueryBoundary>
    </Panel>
  )
}
