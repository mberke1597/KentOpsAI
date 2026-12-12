import { Heading } from '@astryxdesign/core/Heading'
import { VStack } from '@astryxdesign/core/VStack'
import { dash } from '../i18n/dash'
import { MapPanel } from '../map/map-panel'
import { ExecutiveSummaryPanel } from './overview/executive-summary'
import { AppCardGroups, SummaryTiles } from './overview/app-cards'
import { AgentsPanel, AlarmPanels, IncidentsAndFixes, KnowledgeAndWeekly } from './overview/sections'
import { ServicesTable } from './overview/services-table'

/** "Genel bakış": the executive overview (route "/"). */
export function OverviewPage() {
  return (
    <VStack gap={5}>
      <Heading level={1}>{dash.overview.title}</Heading>
      <ExecutiveSummaryPanel />
      <SummaryTiles />
      <AppCardGroups />
      <MapPanel />
      <IncidentsAndFixes />
      <AgentsPanel />
      <AlarmPanels />
      <KnowledgeAndWeekly />
      <ServicesTable />
    </VStack>
  )
}
