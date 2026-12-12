import { Button } from '@astryxdesign/core/Button'
import { HStack } from '@astryxdesign/core/HStack'
import { MetadataList, MetadataListItem } from '@astryxdesign/core/MetadataList'
import { Text } from '@astryxdesign/core/Text'
import { useOverview, useSummary } from '../../api/dashboard'
import { HealthLabel } from '../../components/health-label'
import { Panel } from '../../components/panel'
import { QueryBoundary } from '../../components/query-boundary'
import { dash } from '../../i18n/dash'
import { formatDateTime } from '../../lib/format'

export function ExecutiveSummaryPanel() {
  const query = useSummary()
  const overview = useOverview()
  return (
    <QueryBoundary query={query}>
      {(summary) => (
        <Panel
          id="ozet"
          title={dash.overview.execTitle}
          hasAccent
          endContent={
            <HStack gap={3} align="center">
              {overview.data ? (
                <HealthLabel health={overview.data.cityStatus} label={dash.status.summary[overview.data.cityStatus]} />
              ) : null}
              <Text type="supporting">{dash.overview.asOf(formatDateTime(summary.generatedAt))}</Text>
            </HStack>
          }
        >
          <MetadataList label={{ position: 'start', width: '10rem' }}>
            {summary.items.map((item) => (
              <MetadataListItem key={item.id} label={dash.execLabels[item.id] ?? dash.execFallbackLabel}>
                <HStack gap={2} align="center" wrap="wrap">
                  <Text>{item.textTr}</Text>
                  {item.id === 'karar' ? (
                    <Button
                      label={dash.review}
                      onClick={() => document.getElementById('duzeltmeler')?.scrollIntoView({ behavior: 'smooth' })}
                    />
                  ) : null}
                </HStack>
              </MetadataListItem>
            ))}
          </MetadataList>
        </Panel>
      )}
    </QueryBoundary>
  )
}
