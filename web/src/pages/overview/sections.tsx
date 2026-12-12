import { useMemo, useState, type ReactNode } from 'react'
import * as stylex from '@stylexjs/stylex'
import { HStack } from '@astryxdesign/core/HStack'
import { List, ListItem } from '@astryxdesign/core/List'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Table } from '@astryxdesign/core/Table'
import { Text } from '@astryxdesign/core/Text'
import { ToggleButton, ToggleButtonGroup } from '@astryxdesign/core/ToggleButton'
import { Token } from '@astryxdesign/core/Token'
import { VStack } from '@astryxdesign/core/VStack'
import {
  useAgents,
  useFallbackNow,
  useAiUsage,
  useAlarmStats,
  useApps,
  useFixPrs,
  useKpis,
  useOpenIncidents,
  useOverview,
  useSkillCards,
} from '../../api/dashboard'
import type { AgentState, Kpis } from '../../api/types'
import { DonutChart, GroupedBarChart, TrendChart } from '../../charts'
import { FixList, IncidentList, KnowledgeList } from '../../components/lists'
import { Panel } from '../../components/panel'
import { QueryBoundary } from '../../components/query-boundary'
import { isDemo } from '../../demo/mode'
import { dash } from '../../i18n/dash'
import { formatNumber, minutesBetween, weekLabels } from '../../lib/format'

const styles = stylex.create({
  two: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 26rem), 1fr))',
    gap: 'var(--spacing-5)',
    alignItems: 'start',
  },
  legend: { flex: 1, minWidth: '12rem' },
})

/** Two panels side by side; stacks when narrow. */
export function TwoColumns({ children }: { children: ReactNode }) {
  return <VStack xstyle={styles.two}>{children}</VStack>
}

export function IncidentsAndFixes() {
  const incidents = useOpenIncidents()
  const fixes = useFixPrs()
  const apps = useApps()
  const overview = useOverview()
  const fallbackNow = useFallbackNow()
  const asOf = overview.data?.generatedAt ?? fallbackNow
  return (
    <TwoColumns>
      <Panel id="olaylar" title={dash.incidents.title}>
        <QueryBoundary query={incidents}>{(list) => <IncidentList incidents={list} asOf={asOf} />}</QueryBoundary>
      </Panel>
      <Panel id="duzeltmeler" title={dash.fixes.title} note={dash.fixes.note}>
        <QueryBoundary query={fixes}>{(list) => <FixList fixes={list} apps={apps.data ?? []} />}</QueryBoundary>
      </Panel>
    </TwoColumns>
  )
}

const agentVariant = {
  running: 'success',
  idle: 'neutral',
  error: 'error',
  offline: 'neutral',
} as const satisfies Record<AgentState, 'success' | 'neutral' | 'error'>

type AgentRow = {
  id: string
  name: string
  tag: string
  text: string
  skills: string[]
  state: AgentState
  lastRunAt: string | null
  tasks: number
}

function lastRun(iso: string | null, asOf: string): string {
  if (!iso) return dash.agents.never
  const minutes = minutesBetween(iso, asOf)
  return minutes < 120 ? dash.agents.minutesAgo(minutes) : dash.agents.hoursAgo(Math.round(minutes / 60))
}

export function AgentsPanel() {
  const agents = useAgents()
  const usage = useAiUsage()
  const overview = useOverview()
  const fallbackNow = useFallbackNow()
  const asOf = overview.data?.generatedAt ?? fallbackNow
  const rows = useMemo<AgentRow[] | undefined>(() => {
    if (!agents.data) return undefined
    const own = agents.data.map<AgentRow>((a) => ({
      id: a.id,
      name: a.displayName,
      tag: dash.agents.kind[a.kind],
      text: dash.agents.info[a.kind].text,
      skills: dash.agents.info[a.kind].skills,
      state: a.state,
      lastRunAt: a.lastRunAt ?? null,
      tasks: a.tasksHandled,
    }))
    // Platform rows come from the AI usage numbers: gateway and the local model.
    const u = usage.data
    if (u) {
      own.push(
        { id: 'model-gateway', name: dash.agents.gateway.name, tag: dash.agents.platform, text: dash.agents.gateway.text, skills: ['redact_pii'], state: 'running', lastRunAt: asOf, tasks: u.requests },
        { id: 'local-model', name: u.model.name ? `Yerel model (${u.model.name})` : 'Yerel model', tag: dash.agents.platform, text: dash.agents.model.text, skills: [], state: 'running', lastRunAt: asOf, tasks: u.requests },
      )
    }
    return own
  }, [agents.data, usage.data, asOf])
  const query = { data: rows, isPending: agents.isPending, isError: agents.isError, refetch: agents.refetch }
  return (
    <Panel id="ajanlar" title={dash.agents.title} note={dash.agents.note}>
      <QueryBoundary query={query}>
        {(data) => (
          <Table<AgentRow>
            data={data}
            idKey="id"
            density="compact"
            textOverflow="wrap"
            columns={[
              {
                key: 'name',
                header: dash.agents.colAgent,
                renderCell: (agent) => (
                  <VStack gap={0.5}>
                    <HStack gap={2} align="center">
                      <Text weight="medium">{agent.name}</Text>
                      <Token label={agent.tag} size="sm" />
                    </HStack>
                    {agent.skills.length ? (
                      <Text type="supporting" size="xsm">
                        {agent.skills.join(', ')}
                      </Text>
                    ) : null}
                  </VStack>
                ),
              },
              { key: 'text', header: dash.agents.colWhat, renderCell: (agent) => <Text>{agent.text}</Text> },
              {
                key: 'state',
                header: dash.agents.colState,
                renderCell: (agent) => (
                  <HStack gap={1} align="center">
                    <StatusDot variant={agentVariant[agent.state]} label={dash.agents.state[agent.state]} />
                    <Text type="supporting" weight="medium">
                      {dash.agents.state[agent.state]}
                    </Text>
                  </HStack>
                ),
              },
              { key: 'lastRunAt', header: dash.agents.colLast, renderCell: (agent) => <Text>{lastRun(agent.lastRunAt, asOf)}</Text> },
              {
                key: 'tasks',
                header: dash.agents.colTasks,
                align: 'end',
                renderCell: (agent) => <Text hasTabularNumbers>{formatNumber(agent.tasks, 0)}</Text>,
              },
            ]}
          />
        )}
      </QueryBoundary>
    </Panel>
  )
}

export function AlarmPanels() {
  const query = useAlarmStats()
  return (
    <QueryBoundary query={query}>
      {(stats) => {
        const { opened, closedByAi, closedByTeam, open } = stats.thisWeek
        const closed = closedByAi + closedByTeam
        const total = closed + open
        const percent = total ? Math.round((closed / total) * 100) : 0
        const segments = [
          { label: dash.alarms.byAi, value: closedByAi, color: 'var(--kentops-ok)' },
          { label: dash.alarms.byTeam, value: closedByTeam, color: 'var(--kentops-series-2)' },
          { label: dash.alarms.open, value: open, color: 'var(--color-accent)' },
        ]
        const labels = weekLabels(stats.weeks.map((w) => w.weekStart))
        const weekOpened = stats.weeks.map((w) => w.opened)
        return (
          <TwoColumns>
            <Panel id="alarm" title={dash.alarms.title(opened, closed)}>
              <HStack gap={5} align="center" wrap="wrap">
                <DonutChart
                  segments={segments}
                  centerValue={`%${percent}`}
                  centerLabel={dash.alarms.donutCenter}
                  ariaLabel={dash.alarms.donutAria(percent)}
                />
                <List xstyle={styles.legend}>
                  {segments.map((s) => (
                    <ListItem
                      key={s.label}
                      itemKey={s.label}
                      startContent={
                        <svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true">
                          <rect width="14" height="14" rx="3" style={{ fill: s.color }} />
                        </svg>
                      }
                      label={s.label}
                      endContent={
                        <Text hasTabularNumbers>{`${s.value} · %${formatNumber(total ? (s.value / total) * 100 : 0, 0)}`}</Text>
                      }
                    />
                  ))}
                </List>
              </HStack>
            </Panel>
            <Panel id="alarmhafta" title={dash.alarms.weeklyTitle(weekOpened[0] ?? 0, weekOpened[weekOpened.length - 1] ?? 0)}>
              <GroupedBarChart
                labels={labels}
                seriesA={weekOpened}
                seriesB={stats.weeks.map((w) => w.closed)}
                nameA={dash.alarms.opened}
                nameB={dash.alarms.closed}
                colorA="var(--kentops-series)"
                colorB="var(--kentops-ok)"
                ariaLabel={dash.alarms.barsAria}
              />
            </Panel>
          </TwoColumns>
        )
      }}
    </QueryBoundary>
  )
}

interface Metric {
  key: string
  name: string
  unit: string
  decimals: number
  values: number[]
  headline: string
}

/** Builds the four weekly KPI lines (contract v1 gives raw weekly numbers, not headlines). */
export function buildMetrics(kpis: Kpis): Metric[] {
  const col = (pick: (w: Kpis['weeks'][number]) => number | null) => kpis.weeks.map((w) => pick(w) ?? 0)
  const first = <T,>(v: T[]) => v[0] as T
  const last = <T,>(v: T[]) => v[v.length - 1] as T
  const n = kpis.weeks.length
  const mttr = col((w) => w.mttrMinutes)
  const ttd = col((w) => w.timeToDetectMinutes)
  const inc = col((w) => w.incidentCount)
  const ai = col((w) => w.aiResponseSeconds)
  const f = (v: number, d: number) => formatNumber(v, d)
  return [
    { key: 'cozum', name: 'Çözüm süresi', unit: ' dk', decimals: 0, values: mttr, headline: `Çözüm süresi ${isDemo ? 'bugün' : `${n} haftada`} ${f(first(mttr), 0)} dakikadan ${f(last(mttr), 0)} dakikaya ${last(mttr) <= first(mttr) ? 'indi' : 'çıktı'}` },
    { key: 'fark', name: 'Fark etme süresi', unit: ' dk', decimals: 1, values: ttd, headline: `Sorunlar ${isDemo ? 'şu an' : 'bu hafta'} ${f(last(ttd), 1)} dakikada fark edildi, ${isDemo ? 'bir saat önce' : 'geçen hafta'} ${f(ttd[n - 2] ?? 0, 1)} dakikaydı` },
    { key: 'olay', name: 'Olay sayısı', unit: '', decimals: 0, values: inc, headline: isDemo ? `Şu anki saatte ${f(last(inc), 0)} olay var` : `Haftalık olay sayısı ${f(first(inc), 0)}’dan ${f(last(inc), 0)}’e ${last(inc) <= first(inc) ? 'düştü' : 'çıktı'}` },
    { key: 'ai', name: 'Yapay zekâ yanıt süresi', unit: ' sn', decimals: 1, values: ai, headline: last(ai) <= first(ai) ? isDemo ? 'Yapay zekâ gün içinde daha hızlı yanıt veriyor' : 'Yapay zekâ her hafta biraz daha hızlı yanıt veriyor' : 'Yapay zekâ yanıt süresi uzadı' },
  ]
}

function WeeklyChart() {
  const query = useKpis()
  const [key, setKey] = useState('cozum')
  return (
    <QueryBoundary query={query}>
      {(kpis) => {
        const metrics = buildMetrics(kpis)
        const metric = metrics.find((m) => m.key === key) ?? metrics[0]
        if (!metric) return null
        return (
          <Panel id="hafta" title={metric.headline} note={dash.weekly.subtitle}>
            <ToggleButtonGroup
              label={dash.weekly.chips}
              type="single"
              value={metric.key}
              onChange={(value) => typeof value === 'string' && setKey(value)}
            >
              {metrics.map((m) => (
                <ToggleButton key={m.key} value={m.key} label={m.name}>
                  {m.name}
                </ToggleButton>
              ))}
            </ToggleButtonGroup>
            <TrendChart
              labels={weekLabels(kpis.weeks.map((w) => w.weekStart), true)}
              values={metric.values}
              unit={metric.unit}
              decimals={metric.decimals}
              ariaLabel={dash.weekly.aria}
            />
          </Panel>
        )
      }}
    </QueryBoundary>
  )
}

export function KnowledgeAndWeekly() {
  const cards = useSkillCards()
  const apps = useApps()
  const reused = cards.data?.filter((c) => c.incidents.some((i) => i.role === 'reused')).length ?? 0
  return (
    <TwoColumns>
      <Panel
        id="bilgi"
        title={dash.knowledge.title}
        note={cards.data ? dash.knowledge.note(reused, cards.data.length) : undefined}
      >
        <QueryBoundary query={cards}>{(data) => <KnowledgeList cards={data} apps={apps.data ?? []} />}</QueryBoundary>
      </Panel>
      <WeeklyChart />
    </TwoColumns>
  )
}
