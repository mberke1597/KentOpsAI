import dagre from '@dagrejs/dagre'
import type { ServiceStatus, Topology } from '../api/types'

export const NODE_W = 168
export const NODE_H = 40

export type GraphNode = {
  id: string
  label: string
  status: ServiceStatus
  role: 'failing' | 'blast' | 'normal'
  x: number
  y: number
}
export type GraphEdge = { from: string; to: string; points: { x: number; y: number }[]; hot: boolean }
export type GraphLayout = { width: number; height: number; nodes: GraphNode[]; edges: GraphEdge[]; blastCount: number }

/** Services that (transitively) use any failing service: the blast radius. Edges read "from uses to". */
export function blastRadius(edges: Topology['edges'], failing: Set<string>): Set<string> {
  const usersOf = new Map<string, string[]>()
  for (const { from, to } of edges) usersOf.set(to, [...(usersOf.get(to) ?? []), from])
  const seen = new Set<string>()
  const queue = [...failing]
  while (queue.length) {
    const next = queue.pop() as string
    for (const user of usersOf.get(next) ?? []) {
      if (!seen.has(user) && !failing.has(user)) {
        seen.add(user)
        queue.push(user)
      }
    }
  }
  return seen
}

/**
 * Lays out the focus services plus their direct neighbours (left to right, dagre).
 * `failingIds` are failing in addition to any node whose status is "bad".
 */
export function layoutGraph(topology: Topology, focusIds: string[], failingIds: string[] = []): GraphLayout {
  const byId = new Map(topology.nodes.map((n) => [n.id, n]))
  const focus = new Set(focusIds.filter((id) => byId.has(id)))
  const shown = new Set(focus)
  for (const { from, to } of topology.edges) {
    if (focus.has(from) && byId.has(to)) shown.add(to)
    if (focus.has(to) && byId.has(from)) shown.add(from)
  }
  const failing = new Set([...shown].filter((id) => failingIds.includes(id) || byId.get(id)?.status === 'bad'))
  const blast = blastRadius(topology.edges, failing)

  const g = new dagre.graphlib.Graph()
  g.setGraph({ rankdir: 'LR', nodesep: 14, ranksep: 56, marginx: 8, marginy: 8 })
  g.setDefaultEdgeLabel(() => ({}))
  for (const id of shown) g.setNode(id, { width: NODE_W, height: NODE_H })
  const edges = topology.edges.filter((e) => shown.has(e.from) && shown.has(e.to))
  for (const e of edges) g.setEdge(e.from, e.to)
  dagre.layout(g)

  const graph = g.graph()
  return {
    width: Math.ceil(graph.width ?? NODE_W),
    height: Math.ceil(graph.height ?? NODE_H),
    blastCount: [...shown].filter((id) => blast.has(id)).length,
    nodes: [...shown].map((id) => {
      const pos = g.node(id)
      const node = byId.get(id)!
      return {
        id,
        label: node.displayName,
        status: node.status,
        role: failing.has(id) ? 'failing' : blast.has(id) ? 'blast' : 'normal',
        x: pos.x - NODE_W / 2,
        y: pos.y - NODE_H / 2,
      }
    }),
    edges: edges.map((e) => ({
      ...e,
      points: g.edge(e.from, e.to).points,
      hot: failing.has(e.to) || blast.has(e.to),
    })),
  }
}
