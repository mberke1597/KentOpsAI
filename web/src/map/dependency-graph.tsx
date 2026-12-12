import { useMemo } from 'react'
import * as stylex from '@stylexjs/stylex'
import { useNavigate } from 'react-router'
import { HStack } from '@astryxdesign/core/HStack'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { useTopology } from '../api/dashboard'
import type { ServiceStatus } from '../api/types'
import { Panel } from '../components/panel'
import { graphText } from '../i18n/map'
import { appOfService } from '../lib/apps'
import { layoutGraph, NODE_H, NODE_W, type GraphNode } from './graph-layout'

const styles = stylex.create({
  scroll: { overflowX: 'auto', maxWidth: '100%' },
  svg: { display: 'block', height: 'auto', maxWidth: 'none' },
  node: {
    cursor: 'pointer',
    outlineStyle: 'none',
    ':focus-visible': { outlineStyle: 'solid', outlineWidth: '0.1875rem', outlineColor: 'var(--color-accent)' },
  },
  card: { fill: 'var(--color-background-card)', stroke: 'var(--color-border)', strokeWidth: 1 },
  failing: { stroke: 'var(--kentops-bad-solid)', strokeWidth: 3 },
  blast: { stroke: 'var(--kentops-warn)', strokeWidth: 2.5, strokeDasharray: '5 3' },
  label: { fontSize: '0.75rem', fontWeight: 600, fill: 'var(--color-text-primary)' },
  sub: { fontSize: '0.6875rem', fill: 'var(--color-text-secondary)' },
  edge: { fill: 'none', stroke: 'var(--color-text-secondary)', strokeWidth: 1.2, opacity: 0.6 },
  edgeHot: { stroke: 'var(--kentops-bad-solid)', strokeWidth: 2, opacity: 1 },
  arrow: { fill: 'var(--color-text-secondary)' },
  dotOk: { fill: 'var(--kentops-ok)' },
  dotWarn: { fill: 'var(--kentops-warn)' },
  dotBad: { fill: 'var(--kentops-bad-solid)' },
})

const dot: Record<ServiceStatus, keyof typeof styles> = { ok: 'dotOk', warn: 'dotWarn', bad: 'dotBad' }
const statusWord = { ok: graphText.healthy, warn: graphText.warn, bad: graphText.failing } as const

function truncate(text: string, max: number) {
  return text.length > max ? `${text.slice(0, max - 1)}…` : text
}

function Node({ node, onOpen }: { node: GraphNode; onOpen: (id: string) => void }) {
  const roleLabel = node.role === 'failing' ? graphText.failing : node.role === 'blast' ? graphText.blast : statusWord[node.status]
  const opens = appOfService(node.id) !== undefined
  return (
    <g
      {...stylex.props(styles.node)}
      transform={`translate(${node.x} ${node.y})`}
      role={opens ? 'link' : 'img'}
      tabIndex={opens ? 0 : undefined}
      aria-label={opens ? graphText.open(node.label, roleLabel) : `${node.label}: ${roleLabel}`}
      onClick={() => opens && onOpen(node.id)}
      onKeyDown={(event) => {
        if (opens && (event.key === 'Enter' || event.key === ' ')) {
          event.preventDefault()
          onOpen(node.id)
        }
      }}
    >
      <title>{`${node.label}: ${roleLabel}`}</title>
      <rect
        width={NODE_W}
        height={NODE_H}
        rx={8}
        {...stylex.props(styles.card, node.role === 'failing' && styles.failing, node.role === 'blast' && styles.blast)}
      />
      <circle cx={14} cy={NODE_H / 2} r={5} {...stylex.props(styles[dot[node.status]])} />
      <text x={26} y={17} {...stylex.props(styles.label)}>
        {truncate(node.label, 22)}
      </text>
      <text x={26} y={31} {...stylex.props(styles.sub)}>
        {roleLabel}
      </text>
    </g>
  )
}

function Legend({ hasFailure }: { hasFailure: boolean }) {
  return (
    <HStack gap={4} wrap="wrap" align="center">
      {(['ok', 'warn', 'bad'] as const).map((status) => (
        <HStack key={status} gap={1} align="center">
          <StatusDot variant={status === 'ok' ? 'success' : status === 'warn' ? 'warning' : 'error'} label={statusWord[status]} />
          <Text type="supporting">{statusWord[status]}</Text>
        </HStack>
      ))}
      {hasFailure ? <Text type="supporting">{`${graphText.failing}: kalın kırmızı çerçeve · ${graphText.blast}: kesikli turuncu çerçeve`}</Text> : null}
    </HStack>
  )
}

/**
 * Service dependency graph (SVG, dagre layout) for the focus services and their direct neighbours.
 * The failing service and everything that uses it (the blast radius) are highlighted.
 * Renders nothing when the topology is unavailable, so it never blocks the page around it.
 */
export function DependencyGraph({ focusIds, failingIds, title = graphText.title }: { focusIds: string[]; failingIds?: string[]; title?: string }) {
  const query = useTopology()
  const navigate = useNavigate()
  const layout = useMemo(
    () => (query.data ? layoutGraph(query.data, focusIds, failingIds) : undefined),
    [query.data, focusIds, failingIds],
  )
  if (!layout || layout.nodes.length === 0) return null
  const hasFailure = layout.nodes.some((n) => n.role !== 'normal')
  return (
    <Panel id="bagimlilik" title={title} note={graphText.note}>
      <VStack gap={3}>
        <Legend hasFailure={hasFailure} />
        {layout.blastCount > 0 ? <Text weight="medium">{graphText.blastCount(layout.blastCount)}</Text> : null}
        <VStack xstyle={styles.scroll}>
          <svg
            {...stylex.props(styles.svg)}
            width={layout.width}
            height={layout.height}
            viewBox={`0 0 ${layout.width} ${layout.height}`}
            role="group"
            aria-label={graphText.label}
          >
            <defs>
              <marker id="ok-ok-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
                <path d="M 0 0 L 10 5 L 0 10 z" {...stylex.props(styles.arrow)} />
              </marker>
            </defs>
            {layout.edges.map((edge) => (
              <path
                key={`${edge.from}>${edge.to}`}
                d={edge.points.map((p, i) => `${i === 0 ? 'M' : 'L'} ${p.x} ${p.y}`).join(' ')}
                markerEnd="url(#ok-ok-arrow)"
                {...stylex.props(styles.edge, edge.hot && styles.edgeHot)}
              />
            ))}
            {layout.nodes.map((node) => (
              <Node
                key={node.id}
                node={node}
                onOpen={(id) => {
                  const app = appOfService(id)
                  if (app) void navigate(`/uygulama/${app}`)
                }}
              />
            ))}
          </svg>
        </VStack>
      </VStack>
    </Panel>
  )
}
