import { HStack } from '@astryxdesign/core/HStack'
import { Heading } from '@astryxdesign/core/Heading'
import { Link } from '@astryxdesign/core/Link'
import { Table } from '@astryxdesign/core/Table'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { useApps } from '../../api/dashboard'
import { AppIcon, appChartColor } from '../../components/app-icon'
import { HealthLabel } from '../../components/health-label'
import { LanguageTag } from '../../components/language-tag'
import { Panel } from '../../components/panel'
import { QueryBoundary } from '../../components/query-boundary'
import { dash } from '../../i18n/dash'
import { formatAvailability } from '../../lib/format'
import { groupByLanguage, type AppView } from '../../lib/apps'

/** Tiny bar strip of the last 12 hours; bars above 5 percent errors turn red. */
function ErrorBars({ app }: { app: AppView }) {
  const values = app.errorRateSeries24h.slice(-12)
  const max = Math.max(...values, 1)
  const width = 8
  return (
    <svg
      width={values.length * width}
      height="28"
      viewBox={`0 0 ${values.length * width} 28`}
      role="img"
      aria-label={dash.services.errorsAria}
    >
      {values.map((v, i) => {
        const h = Math.max(2, (v / max) * 28)
        return (
          <rect
            key={i}
            x={i * width}
            y={28 - h}
            width="6"
            height={h}
            rx="1"
            style={{ fill: v > 5 ? 'var(--kentops-bad-solid)' : appChartColor(app.id) }}
          />
        )
      })}
    </svg>
  )
}

export function ServicesTable() {
  const query = useApps()
  return (
    <Panel id="hizmetler" title={dash.services.title} note={dash.services.lead}>
      <QueryBoundary query={query}>
        {(apps) => (
          <VStack gap={4}>
            <Text weight="medium" color="accent">
              {dash.services.band}
            </Text>
            {groupByLanguage(apps).map((group) => (
              <VStack gap={2} key={group.language}>
                <HStack gap={2} align="center">
                  <LanguageTag language={group.language} />
                  <Heading level={3}>{dash.overview.group(group.language, group.apps.length)}</Heading>
                </HStack>
                <Table<AppView>
                  data={group.apps}
                  idKey="id"
                  hasHover
                  columns={[
                    {
                      key: 'name',
                      header: dash.services.colService,
                      renderCell: (app) => (
                        <HStack gap={3} align="center">
                          <AppIcon id={app.id} initial={app.initial} />
                          <VStack>
                            <Link href={`/uygulama/${app.id}`} color="primary" weight="medium">
                              {app.name}
                            </Link>
                            <Text type="supporting" size="xsm">
                              {dash.services.teamSuffix(app.team)}
                            </Text>
                          </VStack>
                        </HStack>
                      ),
                    },
                    { key: 'health', header: dash.services.colStatus, renderCell: (app) => <HealthLabel health={app.health} /> },
                    {
                      key: 'availability30d',
                      header: dash.services.colAvail,
                      align: 'end',
                      renderCell: (app) => <Text hasTabularNumbers>{formatAvailability(app.availability30d)}</Text>,
                    },
                    { key: 'errorRateSeries24h', header: dash.services.colErrors, renderCell: (app) => <ErrorBars app={app} /> },
                    {
                      key: 'openIncidents',
                      header: dash.services.colIncidents,
                      align: 'end',
                      renderCell: (app) => <Text hasTabularNumbers>{String(app.openIncidents)}</Text>,
                    },
                    {
                      key: 'mttrMinutes',
                      header: dash.services.colMttr,
                      align: 'end',
                      renderCell: (app) => <Text hasTabularNumbers>{app.mttrMinutes === null ? '–' : `${Math.round(app.mttrMinutes)} dk`}</Text>,
                    },
                  ]}
                />
              </VStack>
            ))}
          </VStack>
        )}
      </QueryBoundary>
    </Panel>
  )
}
