import type { ReactNode } from 'react'
import * as stylex from '@stylexjs/stylex'
import { useParams } from 'react-router'
import { Button } from '@astryxdesign/core/Button'
import { Card } from '@astryxdesign/core/Card'
import { EmptyState } from '@astryxdesign/core/EmptyState'
import { HStack } from '@astryxdesign/core/HStack'
import { Heading } from '@astryxdesign/core/Heading'
import { Table } from '@astryxdesign/core/Table'
import { Text } from '@astryxdesign/core/Text'
import { Token } from '@astryxdesign/core/Token'
import { VStack } from '@astryxdesign/core/VStack'
import { useApps, useFixPrs, useOpenIncidents, useOverview, useSkillCards } from '../api/dashboard'
import type { ServiceOverview } from '../api/types'
import { AreaChart } from '../charts'
import { AppIcon, appChartColor, appSolid } from '../components/app-icon'
import { FixList, IncidentList, KnowledgeList } from '../components/lists'
import { Panel } from '../components/panel'
import { QueryBoundary } from '../components/query-boundary'
import { dash } from '../i18n/dash'
import { appConfig, appOfService, appsOfIncident, isAppId, type AppId, type AppView } from '../lib/apps'
import { formatAvailability, formatNumber, formatPercent, hourLabel } from '../lib/format'
import { DependencyGraph } from '../map/dependency-graph'
import { MapPanel } from '../map/map-panel'
import { TwoColumns } from './overview/sections'

const styles = stylex.create({
  hero: { color: 'var(--kentops-on-solid)', padding: 'var(--spacing-5)' },
  kpis: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 13.75rem), 1fr))',
    gap: 'var(--spacing-4)',
  },
  badge: { marginInlineStart: 'auto' },
})

function Hero({ app, note }: { app: AppView; note: string }) {
  return (
    <Card padding={0} xstyle={[styles.hero, appSolid[app.id]]}>
      <HStack gap={4} align="center" wrap="wrap">
        <AppIcon id={app.id} initial={app.initial} size="lg" />
        <VStack gap={0.5}>
          <Heading level={1} color="inherit">
            {app.name}
          </Heading>
          <Text type="inherit">{note}</Text>
        </VStack>
        <Text type="inherit" weight="medium" xstyle={styles.badge}>
          {dash.app.badge(app.language, dash.status.up[app.upState], dash.status.health[app.health], app.team)}
        </Text>
      </HStack>
    </Card>
  )
}

function Kpi({ value, label, note, isBad }: { value: string; label: string; note: string; isBad?: boolean }) {
  return (
    <Card padding={4}>
      <VStack gap={0.5}>
        <Text size="3xl" hasTabularNumbers>
          {value}
        </Text>
        <Text type="supporting">{label}</Text>
        <Text type="supporting" weight="medium">
          {isBad === undefined ? note : `${isBad ? '▼' : '▲'} ${note}`}
        </Text>
      </VStack>
    </Card>
  )
}

function DependencyChips({ ids, empty, apps }: { ids: AppId[]; empty: string; apps: AppView[] }) {
  if (ids.length === 0) return <Text type="supporting">{empty}</Text>
  return (
    <HStack gap={2} wrap="wrap">
      {ids.map((id) => {
        const other = apps.find((a) => a.id === id)
        return (
          <Button
            key={id}
            size="sm"
            label={`${appConfig[id].name} · ${other ? dash.status.health[other.health] : ''}`}
            href={`/uygulama/${id}`}
          />
        )
      })}
    </HStack>
  )
}

/** Renders only the sections that have data; empty ones collapse into one status line. */
function Extras({
  incidents,
  fixes,
  links,
  cards,
  emptyNote,
}: {
  incidents: ReactNode
  fixes: ReactNode
  links: ReactNode
  cards: ReactNode
  emptyNote: string
}) {
  const present = [incidents, fixes, links, cards].filter((n) => n !== null)
  const missing = 4 - present.length
  return (
    <>
      {[[incidents, fixes], [links, cards]].map((pair, i) => {
        const shown = pair.filter((n) => n !== null)
        return shown.length === 0 ? null : <TwoColumns key={i}>{shown}</TwoColumns>
      })}
      {missing > 0 ? <Text type="supporting">{emptyNote}</Text> : null}
    </>
  )
}

function AppContent({ app, apps }: { app: AppView; apps: AppView[] }) {
  const overview = useOverview()
  const incidents = useOpenIncidents()
  const fixes = useFixPrs()
  const cards = useSkillCards()
  const mine = (incidents.data ?? []).filter((i) => appsOfIncident(i).includes(app.id))
  const myFixes = (fixes.data ?? []).filter((f) => appOfService(f.service) === app.id)
  const team = app.services[0]?.team
  const myCards = (cards.data ?? []).filter(
    (c) => c.usedByServices.some((s) => appOfService(s) === app.id) || c.team === team,
  )
  const hasLinks = app.dependsOn.length > 0 || app.usedBy.length > 0 || Boolean(app.usersAffected)
  const color = appChartColor(app.id)
  const xLabels = app.seriesTimestamps.map(hourLabel)
  const errBad = app.errorRatePct > 5
  const latBad = app.p95Seconds > 3
  const availOk = app.availability30d === null || app.availability30d >= 99.9
  const first = mine[0]
  const note = first ? (first.summaryTr ?? first.title) : dash.app.allGood
  return (
    <VStack gap={5}>
      <Hero app={app} note={note} />
      <VStack xstyle={styles.kpis}>
        <Kpi
          value={formatAvailability(app.availability30d)}
          label={dash.app.kpiAvail}
          note={availOk ? dash.app.kpiAvailGood : dash.app.kpiAvailBad}
          isBad={!availOk}
        />
        <Kpi
          value={formatPercent(app.errorRatePct, 1)}
          label={dash.app.kpiErr}
          note={errBad ? dash.app.kpiErrBad : dash.app.kpiErrGood}
          isBad={errBad}
        />
        <Kpi
          value={`${formatNumber(app.p95Seconds, 1)} sn`}
          label={dash.app.kpiP95}
          note={latBad ? dash.app.kpiP95Bad : dash.app.kpiP95Good}
          isBad={latBad}
        />
        <Kpi
          value={app.mttrMinutes === null ? '–' : `${Math.round(app.mttrMinutes)} dk`}
          label={dash.app.kpiMttr}
          note={dash.app.kpiMttrNote}
        />
      </VStack>
      {app.errorRateSeries24h.length < 24 ? <Text type="supporting">{dash.app.collecting}</Text> : null}
      <TwoColumns>
        <Panel id="hata" title={errBad ? dash.app.errTitleBad : dash.app.errTitleGood} note={dash.app.errSub}>
          <AreaChart values={app.errorRateSeries24h} xLabels={xLabels} color={color} unit="%" label={dash.app.chartErr} />
        </Panel>
        <Panel id="yanit" title={latBad ? dash.app.latTitleBad : dash.app.latTitleGood} note={dash.app.latSub}>
          <AreaChart values={app.latencySeries24h} xLabels={xLabels} color={color} unit=" sn" label={dash.app.chartLat} />
        </Panel>
      </TwoColumns>
      <MapPanel appId={app.id} />
      <DependencyGraph
        focusIds={app.services.map((s) => s.id)}
        failingIds={mine.flatMap((i) => i.services)}
        title={dash.app.deps}
      />
      <Extras
        incidents={
          mine.length > 0 ? (
            <Panel title={dash.incidents.title}>
              <IncidentList incidents={mine} asOf={overview.data?.generatedAt ?? app.seriesEndsAt} />
            </Panel>
          ) : null
        }
        fixes={
          myFixes.length > 0 ? (
            <Panel title={dash.fixes.title}>
              <FixList fixes={myFixes} apps={apps} />
            </Panel>
          ) : null
        }
        links={
          hasLinks ? (
            <Panel title={dash.app.deps}>
              <VStack gap={3}>
                {app.dependsOn.length > 0 ? (
                  <>
                    <Text type="supporting" weight="medium">
                      {dash.app.uses}
                    </Text>
                    <DependencyChips ids={app.dependsOn} empty={dash.app.noUses} apps={apps} />
                  </>
                ) : null}
                {app.usedBy.length > 0 ? (
                  <>
                    <Text type="supporting" weight="medium">
                      {dash.app.usedBy}
                    </Text>
                    <DependencyChips ids={app.usedBy} empty={dash.app.noUsedBy} apps={apps} />
                  </>
                ) : null}
                {app.usersAffected ? (
                  <Text type="supporting">{dash.app.affected(formatNumber(app.usersAffected, 0))}</Text>
                ) : null}
              </VStack>
            </Panel>
          ) : null
        }
        cards={
          myCards.length > 0 ? (
            <Panel title={dash.app.cards}>
              <KnowledgeList cards={myCards} apps={apps} />
            </Panel>
          ) : null
        }
        emptyNote={dash.app.quiet(
          ([
            mine.length === 0 ? dash.incidents.none : null,
            myFixes.length === 0 ? dash.app.noFixes : null,
            !hasLinks ? dash.app.noUses : null,
            myCards.length === 0 ? dash.app.noCards : null,
          ] as (string | null)[]).filter((x): x is string => x !== null),
        )}
      />
      <Panel title={dash.app.components}>
        <Table<ServiceOverview>
          data={app.services}
          idKey="id"
          density="compact"
          columns={[
            { key: 'id', header: dash.app.colName, renderCell: (s) => <Text type="code">{s.id}</Text> },
            { key: 'serviceType', header: dash.app.colKind, renderCell: (s) => <Token label={dash.kinds[s.serviceType]} size="sm" /> },
            { key: 'runtime', header: dash.app.colLang, renderCell: (s) => <Text>{s.runtime ?? s.language ?? '–'}</Text> },
          ]}
        />
      </Panel>
    </VStack>
  )
}

/** Per-app tab (route "/uygulama/:id"). */
export function AppPage() {
  const { id } = useParams()
  const apps = useApps()
  if (!isAppId(id)) return <EmptyState title={dash.notFound} />
  return (
    <QueryBoundary query={apps}>
      {(list) => {
        const app = list.find((a) => a.id === id)
        return app ? <AppContent app={app} apps={list} /> : <EmptyState title={dash.notFound} />
      }}
    </QueryBoundary>
  )
}
