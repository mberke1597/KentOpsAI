import { useMemo } from 'react'
import * as stylex from '@stylexjs/stylex'
import { useQuery } from '@tanstack/react-query'
import { useNavigate, useParams } from 'react-router'
import { AppShell } from '@astryxdesign/core/AppShell'
import { Banner } from '@astryxdesign/core/Banner'
import { Badge } from '@astryxdesign/core/Badge'
import { Button } from '@astryxdesign/core/Button'
import { EmptyState } from '@astryxdesign/core/EmptyState'
import { Heading } from '@astryxdesign/core/Heading'
import { HStack } from '@astryxdesign/core/HStack'
import { List, ListItem } from '@astryxdesign/core/List'
import { Spinner } from '@astryxdesign/core/Spinner'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { ApiError, getIncident, listIncidents } from '../api/client'
import { DependencyGraph } from '../map/dependency-graph'
import type { IncidentDetail, IncidentSummary, Severity } from '../api/types'
import { useOpsHub } from '../realtime/use-ops-hub'
import { incidentQueryKey, incidentsQueryKey, type LiveState } from '../realtime/ops-hub'
import { tr } from '../i18n/tr'
import { confidencePercent, incidentCode } from '../lib/pad-number'
import { selectOpenIncidents } from '../lib/incidents'

const styles = stylex.create({
  column: {
    flexGrow: 1,
    flexBasis: 0,
    minWidth: 0,
  },
  detail: {
    flexGrow: 2,
    flexBasis: 0,
    minWidth: 0,
  },
})

const severityColor = {
  info: 'neutral',
  warning: 'warning',
  critical: 'error',
} as const satisfies Record<Severity, 'neutral' | 'warning' | 'error'>

const liveColor = {
  live: 'success',
  connecting: 'neutral',
  offline: 'error',
} as const satisfies Record<LiveState, 'success' | 'neutral' | 'error'>

const liveLabel = {
  live: tr.connection.live,
  connecting: tr.connection.connecting,
  offline: tr.connection.offline,
} as const satisfies Record<LiveState, string>

function SeverityLabel({ severity }: { severity: Severity }) {
  const label = tr.severity[severity]
  return (
    <HStack gap={1} align="center">
      <StatusDot variant={severityColor[severity]} label={label} />
      <Text type="supporting">{label}</Text>
    </HStack>
  )
}

function ConnectionIndicator({ state }: { state: LiveState }) {
  return (
    <HStack gap={1} align="center">
      <StatusDot variant={liveColor[state]} label={liveLabel[state]} />
      <Text type="supporting">{liveLabel[state]}</Text>
    </HStack>
  )
}

function IncidentRows({
  incidents,
  selectedId,
  onSelect,
}: {
  incidents: IncidentSummary[]
  selectedId?: string
  onSelect: (id: string) => void
}) {
  return (
    <List>
      {incidents.map((incident) => (
        <ListItem
          key={incident.id}
          itemKey={incident.id}
          isSelected={incident.id === selectedId}
          onClick={() => onSelect(incident.id)}
          label={incident.title}
          description={
            <HStack gap={2} align="center">
              <Text type="supporting" hasTabularNumbers>
                {incidentCode(incident.number)}
              </Text>
              <Text type="supporting">{incident.team}</Text>
            </HStack>
          }
          endContent={<SeverityLabel severity={incident.severity} />}
        />
      ))}
    </List>
  )
}

function AnalysisBlock({ detail }: { detail: IncidentDetail }) {
  const analysis = detail.latestAnalysis
  if (!analysis) {
    return <Text type="supporting">{tr.detail.noAnalysis}</Text>
  }
  return (
    <VStack gap={2}>
      <Text>{analysis.plainSummaryTr}</Text>
      <Text type="supporting">{`${tr.detail.confidence}: ${confidencePercent(analysis.confidence)}`}</Text>
      {analysis.needsReview ? (
        <HStack gap={1} align="center">
          <StatusDot variant="warning" label={tr.detail.needsReview} />
          <Text>{tr.detail.needsReview}</Text>
        </HStack>
      ) : null}
      <Text type="supporting">{`${tr.detail.model}: ${analysis.model}`}</Text>
    </VStack>
  )
}

function IncidentDetailView({ detail }: { detail: IncidentDetail }) {
  return (
    <VStack gap={3}>
      <Heading level={2}>{detail.title}</Heading>
      <Text type="supporting">{incidentCode(detail.number)}</Text>
      <HStack gap={4} align="center">
        <Text>{`${tr.detail.status}: ${tr.status[detail.status]}`}</Text>
        <SeverityLabel severity={detail.severity} />
      </HStack>
      <Text>{`${tr.detail.team}: ${detail.team}`}</Text>
      <Text>{`${tr.detail.services}: ${detail.services.join(', ')}`}</Text>

      <DependencyGraph focusIds={detail.services} failingIds={detail.services} />

      <Heading level={3}>{tr.detail.summary}</Heading>
      <AnalysisBlock detail={detail} />

      <Heading level={3}>{tr.detail.alerts}</Heading>
      {detail.alerts.length === 0 ? (
        <Text type="supporting">{tr.detail.noAlerts}</Text>
      ) : (
        <List hasDividers>
          {detail.alerts.map((alert) => (
            <ListItem
              key={alert.alertId}
              label={alert.alertname}
              description={
                <Text type="supporting">
                  {`${tr.detail.alertService}: ${alert.service} · ${tr.severity[alert.severity]} · ${tr.alertStatus[alert.status]}`}
                </Text>
              }
            />
          ))}
        </List>
      )}
    </VStack>
  )
}

function DetailPane({ id }: { id?: string }) {
  const detail = useQuery({
    queryKey: incidentQueryKey(id ?? ''),
    queryFn: ({ signal }) => getIncident(id ?? '', signal),
    enabled: Boolean(id),
  })

  if (!id) {
    return <Text type="supporting">{tr.incidents.selectPrompt}</Text>
  }
  if (detail.isPending) {
    return <Spinner label={tr.incidents.detailLoading} />
  }
  if (detail.isError) {
    if (detail.error instanceof ApiError && detail.error.status === 404) {
      return <Text>{tr.incidents.notFound}</Text>
    }
    return (
      <Banner
        status="error"
        title={tr.incidents.detailError}
        endContent={<Button label={tr.incidents.retry} onClick={() => void detail.refetch()} />}
      />
    )
  }
  return <IncidentDetailView detail={detail.data} />
}

export function IncidentsPage() {
  const { id } = useParams()
  const navigate = useNavigate()
  const live = useOpsHub()

  const list = useQuery({
    queryKey: incidentsQueryKey,
    queryFn: ({ signal }) => listIncidents(signal),
  })

  const openIncidents = useMemo(() => selectOpenIncidents(list.data ?? []), [list.data])

  const listContent = (() => {
    if (list.isPending) {
      return <Spinner label={tr.incidents.loading} />
    }
    if (list.isError) {
      return (
        <Banner
          status="error"
          title={tr.incidents.loadError}
          endContent={<Button label={tr.incidents.retry} onClick={() => void list.refetch()} />}
        />
      )
    }
    if (openIncidents.length === 0) {
      return <EmptyState title={tr.incidents.empty} isCompact />
    }
    return (
      <IncidentRows
        incidents={openIncidents}
        selectedId={id}
        onSelect={(incidentId) => navigate(`/incidents/${incidentId}`)}
      />
    )
  })()

  return (
    <AppShell contentPadding={4}>
      <VStack gap={4}>
        <HStack hAlign="between" align="center">
          <Heading level={1}>{tr.app.title}</Heading>
          <ConnectionIndicator state={live} />
        </HStack>
        <HStack gap={4} align="start">
          <VStack gap={2} xstyle={styles.column}>
            <HStack gap={2} align="center">
              <Heading level={2}>{tr.incidents.heading}</Heading>
              {list.isSuccess ? <Badge label={String(openIncidents.length)} /> : null}
            </HStack>
            {listContent}
          </VStack>
          <VStack gap={2} xstyle={styles.detail}>
            <DetailPane id={id} />
          </VStack>
        </HStack>
      </VStack>
    </AppShell>
  )
}
