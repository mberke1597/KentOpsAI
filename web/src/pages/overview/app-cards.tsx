import * as stylex from '@stylexjs/stylex'
import type { StyleXStyles } from '@stylexjs/stylex'
import { Center } from '@astryxdesign/core/Center'
import { Card } from '@astryxdesign/core/Card'
import { ClickableCard } from '@astryxdesign/core/ClickableCard'
import { HStack } from '@astryxdesign/core/HStack'
import { Heading } from '@astryxdesign/core/Heading'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { useAiUsage, useAlarmStats, useApps, useOverview } from '../../api/dashboard'
import type { UpState } from '../../api/types'
import type { AppView } from '../../lib/apps'
import { AppIcon, appSolid } from '../../components/app-icon'
import { ChipGlyph, FunnelGlyph, WarnGlyph } from '../../components/glyphs'
import { HealthLabel } from '../../components/health-label'
import { QueryBoundary } from '../../components/query-boundary'
import { Sparkline } from '../../charts'
import { isDemo } from '../../demo/mode'
import { dash } from '../../i18n/dash'
import { formatAvailability, formatNumber, formatTokens } from '../../lib/format'
import { groupByLanguage } from '../../lib/apps'
import { LanguageTag } from '../../components/language-tag'

const styles = stylex.create({
  grid: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fill, minmax(min(100%, 18.75rem), 1fr))',
    gap: 'var(--spacing-4)',
  },
  tiles: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 15rem), 1fr))',
    gap: 'var(--spacing-4)',
  },
  card: { height: '100%', overflow: 'hidden' },
  strip: { paddingInline: 'var(--spacing-3)', paddingBlock: 'var(--spacing-2)' },
  up: { backgroundColor: 'var(--kentops-up-bg)', color: 'var(--kentops-ok)' },
  part: { backgroundColor: 'var(--kentops-part-bg)', color: 'var(--kentops-warn)' },
  down: { backgroundColor: 'var(--kentops-down-bg)', color: 'var(--kentops-bad)' },
  unknown: { backgroundColor: 'color-mix(in srgb, currentColor 8%, transparent)', color: 'inherit' },
  wave: {
    position: 'relative',
    color: 'var(--kentops-on-solid)',
    borderTopLeftRadius: '50% 1.625rem',
    borderTopRightRadius: '50% 1.625rem',
    paddingInline: 'var(--spacing-3)',
    paddingTop: 'var(--spacing-5)',
    paddingBottom: 'var(--spacing-2)',
    minHeight: '7.375rem',
  },
  spark: { width: '100%', height: '3.5rem' },
  right: { textAlign: 'end' },
  tile: { color: 'var(--kentops-on-solid)', minHeight: '7.375rem' },
  tile1: { backgroundColor: 'var(--kentops-tile-1)' },
  tile2: { backgroundColor: 'var(--kentops-tile-2)' },
  tile3: { backgroundColor: 'var(--kentops-tile-3)' },
  glyph: { opacity: 0.85, marginInlineStart: 'auto', flexShrink: 0 },
})

const upStyle: Record<UpState, StyleXStyles> = { up: styles.up, partial: styles.part, down: styles.down, unknown: styles.unknown }

function AppCard({ app }: { app: AppView }) {
  const upText = dash.status.up[app.upState]
  const hasSeries = app.availabilitySeries30d.length > 0
  const min = hasSeries ? Math.min(...app.availabilitySeries30d) : null
  const max = hasSeries ? Math.max(...app.availabilitySeries30d) : null
  return (
    <ClickableCard
      href={`/uygulama/${app.id}`}
      label={dash.card.open(app.name, upText)}
      padding={0}
      xstyle={styles.card}
    >
      <VStack>
        <HStack align="center" gap={2} xstyle={[styles.strip, upStyle[app.upState]]}>
          <Text type="inherit" size="xsm" weight="bold">
            {upText.toLocaleUpperCase('tr-TR')}
          </Text>
          <Text type="inherit" size="2xs" xstyle={styles.glyph}>
            {dash.card.lastCheck(app.lastCheckSecondsAgo)}
          </Text>
        </HStack>
        <HStack gap={3} align="start" padding={3}>
          <AppIcon id={app.id} initial={app.initial} />
          <VStack gap={0.5}>
            <Text type="large">{app.name}</Text>
            <HealthLabel health={app.health} />
          </VStack>
          <VStack xstyle={styles.right} hAlign="end">
            <Text size="3xl" hasTabularNumbers>
              {formatAvailability(app.availability30d)}
            </Text>
            <Text type="supporting" size="2xs">
              {dash.card.availability}
            </Text>
          </VStack>
        </HStack>
        <VStack xstyle={[styles.wave, appSolid[app.id]]}>
          <VStack xstyle={styles.right} hAlign="end">
            <Text type="inherit" size="2xs">
              {`${dash.card.minDay}: ${formatAvailability(min)}`}
            </Text>
            <Text type="inherit" size="2xs">
              {`${dash.card.maxDay}: ${formatAvailability(max)}`}
            </Text>
          </VStack>
          <Sparkline values={app.availabilitySeries30d.slice(-14)} label={dash.card.sparkLabel} stroke="currentColor" />
        </VStack>
      </VStack>
    </ClickableCard>
  )
}

export function AppCardGroups() {
  const query = useApps()
  return (
    <QueryBoundary query={query}>
      {(apps) => (
        <VStack gap={4}>
          {groupByLanguage(apps).map((group) => (
            <VStack gap={2} key={group.language}>
              <HStack gap={2} align="center">
                <LanguageTag language={group.language} />
                <Heading level={3}>{dash.overview.group(group.language, group.apps.length)}</Heading>
              </HStack>
              <VStack xstyle={styles.grid}>
                {group.apps.map((app) => (
                  <AppCard app={app} key={app.id} />
                ))}
              </VStack>
            </VStack>
          ))}
        </VStack>
      )}
    </QueryBoundary>
  )
}

function Tile({
  tone,
  value,
  title,
  note,
  glyph,
}: {
  tone: 'tile1' | 'tile2' | 'tile3'
  value: string
  title: string
  note: string
  glyph: React.ReactNode
}) {
  return (
    <Card padding={4} xstyle={[styles.tile, styles[tone]]}>
      <HStack gap={3} align="center">
        <VStack gap={0.5}>
          <Text type="inherit" size="3xl">
            {value}
          </Text>
          <Text type="inherit">{title}</Text>
          <Text type="inherit" size="xsm">
            {note}
          </Text>
        </VStack>
        <Center isInline xstyle={styles.glyph}>
          {glyph}
        </Center>
      </HStack>
    </Card>
  )
}

export function SummaryTiles() {
  const overview = useOverview()
  const alarms = useAlarmStats()
  const usage = useAiUsage()
  const active = overview.data?.activeIncidents ?? []
  const high = active.filter((i) => i.severity === 'critical').length
  return (
    <VStack xstyle={styles.tiles}>
      {overview.data ? (
        <Tile
          tone="tile1"
          value={String(overview.data.openIncidents)}
          title={dash.tiles.openIncidents}
          note={dash.tiles.openIncidentsNote(high, active.length - high)}
          glyph={<WarnGlyph />}
        />
      ) : null}
      {alarms.data ? (
        <Tile
          tone="tile2"
          value={`${alarms.data.reduction.alerts} → ${alarms.data.reduction.incidents}`}
          title={dash.tiles.funnel}
          note={dash.tiles.funnelNote}
          glyph={<FunnelGlyph />}
        />
      ) : null}
      {usage.data ? (
        <Tile
          tone="tile3"
          value={dash.tiles.aiTokens(formatTokens(usage.data.tokens.total))}
          title={dash.tiles.ai}
          note={dash.tiles.aiNote(
            formatNumber(usage.data.gpuSeconds / 3600, isDemo ? 1 : 0),
            formatNumber(usage.data.cost.perIncident ?? 0, 1),
            formatNumber(usage.data.budget.usedPercent, 0),
          )}
          glyph={<ChipGlyph />}
        />
      ) : null}
    </VStack>
  )
}
