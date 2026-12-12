import { Button } from '@astryxdesign/core/Button'
import { HStack } from '@astryxdesign/core/HStack'
import { List, ListItem } from '@astryxdesign/core/List'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Text } from '@astryxdesign/core/Text'
import { Token } from '@astryxdesign/core/Token'
import type { FixPr, IncidentSummary, Severity, SkillCardSummary } from '../api/types'
import { dash } from '../i18n/dash'
import { appConfig, appOfService, appsOfIncident, type AppId, type AppView } from '../lib/apps'
import { minutesBetween } from '../lib/format'
import { AppIcon } from './app-icon'

const sevColor = { critical: 'red', warning: 'orange', info: 'gray' } as const satisfies Record<Severity, string>
const sevLabel = { critical: dash.incidents.high, warning: dash.incidents.mid, info: dash.incidents.low } as const

const dayMonth = new Intl.DateTimeFormat('tr-TR', { day: 'numeric', month: 'long', timeZone: 'Europe/Istanbul' })

export function IncidentList({ incidents, asOf }: { incidents: IncidentSummary[]; asOf: string }) {
  if (incidents.length === 0) return <Text type="supporting">{dash.incidents.none}</Text>
  return (
    <List hasDividers>
      {incidents.map((incident) => {
        const names = appsOfIncident(incident)
          .map((id) => appConfig[id].name)
          .join(', ')
        const detail = incident.summaryTr ?? incident.latestAnalysis?.plainSummaryTr
        return (
          <ListItem
            key={incident.id}
            itemKey={incident.id}
            href={`/incidents/${incident.id}`}
            startContent={<Token label={sevLabel[incident.severity]} color={sevColor[incident.severity]} size="sm" />}
            label={incident.title}
            description={<Text type="supporting">{[names, detail].filter(Boolean).join(' · ')}</Text>}
            endContent={
              <Text type="supporting" hasTabularNumbers>
                {dash.incidents.minutes(minutesBetween(incident.createdAt, asOf))}
              </Text>
            }
          />
        )
      })}
    </List>
  )
}

function fixNote(fix: FixPr): string {
  const who = fix.approver ?? ''
  if (fix.state === 'waiting') return dash.fixes.waiting(who || fix.team || '')
  if (fix.state === 'closed') return dash.fixes.closedNote(who)
  return dash.fixes.merged(fix.mergedAt ? dayMonth.format(new Date(fix.mergedAt)) : '', who)
}

export function FixList({ fixes, apps }: { fixes: FixPr[]; apps: AppView[] }) {
  if (fixes.length === 0) return <Text type="supporting">{dash.fixes.none}</Text>
  return (
    <List hasDividers>
      {fixes.map((fix) => {
        const appId = appOfService(fix.service)
        const app = apps.find((a) => a.id === appId)
        return (
          <ListItem
            key={fix.id}
            itemKey={fix.id}
            startContent={app ? <AppIcon id={app.id} initial={app.initial} size="sm" /> : undefined}
            label={`#${fix.number} · ${fix.title}`}
            description={<Text type="supporting">{fixNote(fix)}</Text>}
            endContent={
              fix.state === 'waiting' ? (
                <Button label={dash.fixes.open} variant="primary" href={fix.url} target="_blank" rel="noopener noreferrer" />
              ) : (
                <HStack gap={1} align="center">
                  <StatusDot variant={fix.state === 'merged' ? 'success' : 'neutral'} label={fix.state === 'merged' ? dash.fixes.applied : dash.fixes.closed} />
                  <Text type="supporting" weight="medium">
                    {fix.state === 'merged' ? dash.fixes.applied : dash.fixes.closed}
                  </Text>
                </HStack>
              )
            }
          />
        )
      })}
    </List>
  )
}

/** Cards are written by a team (by id such as "ulasim"); the icon shows the first app of that team. */
export function KnowledgeList({ cards, apps }: { cards: SkillCardSummary[]; apps: AppView[] }) {
  if (cards.length === 0) return <Text type="supporting">{dash.knowledge.none}</Text>
  const teamApp = (team: string) => apps.find((a) => a.services[0]?.team === team)
  const appNamesOf = (services: string[]) => [
    ...new Set(
      services
        .map(appOfService)
        .filter((id): id is AppId => Boolean(id))
        .map((id) => appConfig[id].name),
    ),
  ]
  return (
    <List hasDividers>
      {cards.map((card) => {
        const from = teamApp(card.team)
        return (
          <ListItem
            key={card.id}
            itemKey={card.id}
            startContent={from ? <AppIcon id={from.id} initial={from.initial} size="sm" /> : undefined}
            label={card.title}
            description={
              <Text type="supporting">
                {dash.knowledge.writtenBy(from?.team ?? card.team, appNamesOf(card.usedByServices).join(', '))}
              </Text>
            }
            endContent={
              <Text type="supporting" hasTabularNumbers>
                {dash.knowledge.times(card.useCount)}
              </Text>
            }
          />
        )
      })}
    </List>
  )
}
