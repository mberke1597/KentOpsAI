import * as stylex from '@stylexjs/stylex'
import { formatNumber } from './format'

const VIEW = 180
const CENTER = VIEW / 2
const RADIUS = 70
const STROKE_W = 26
const CIRCUMFERENCE_UNITS = 100

const styles = stylex.create({
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
  },
  centerValue: {
    fontSize: '1.5rem',
    fontWeight: 700,
    fill: 'var(--color-text-primary)',
  },
  centerLabel: {
    fontSize: '0.75rem',
    fill: 'var(--color-text-secondary)',
  },
})

export interface DonutSegment {
  label: string
  value: number
  color: string
}

export interface DonutChartProps {
  segments: DonutSegment[]
  centerValue: string
  centerLabel: string
  ariaLabel: string
}

export function DonutChart({ segments, centerValue, centerLabel, ariaLabel }: DonutChartProps) {
  const total = segments.reduce((sum, segment) => sum + Math.max(0, segment.value), 0)
  const arcs = buildArcs(segments, total)

  return (
    <svg
      {...stylex.props(styles.svg)}
      viewBox={`0 0 ${VIEW} ${VIEW}`}
      role="img"
      aria-label={ariaLabel}
    >
      <circle
        cx={CENTER}
        cy={CENTER}
        r={RADIUS}
        fill="none"
        stroke="var(--color-border)"
        strokeWidth={STROKE_W}
      />
      <g transform={`rotate(-90 ${CENTER} ${CENTER})`}>
        {arcs.map((arc) => (
          <circle
            key={arc.key}
            cx={CENTER}
            cy={CENTER}
            r={RADIUS}
            fill="none"
            stroke={arc.color}
            strokeWidth={STROKE_W}
            pathLength={CIRCUMFERENCE_UNITS}
            strokeDasharray={`${arc.length} ${CIRCUMFERENCE_UNITS - arc.length}`}
            strokeDashoffset={-arc.offset}
          >
            <title>{`${arc.label}: ${formatNumber(arc.value, 0)}`}</title>
          </circle>
        ))}
      </g>
      <text x={CENTER} y={CENTER - 2} textAnchor="middle" dominantBaseline="auto" {...stylex.props(styles.centerValue)}>
        {centerValue}
      </text>
      <text x={CENTER} y={CENTER + 18} textAnchor="middle" dominantBaseline="auto" {...stylex.props(styles.centerLabel)}>
        {centerLabel}
      </text>
    </svg>
  )
}

interface Arc {
  key: string
  label: string
  value: number
  color: string
  length: number
  offset: number
}

// Each arc is a dash of `length` units (out of pathLength=100) starting at `offset`.
function buildArcs(segments: DonutSegment[], total: number): Arc[] {
  if (total <= 0) return []
  let cumulative = 0
  return segments.map((segment, i) => {
    const value = Math.max(0, segment.value)
    const length = (value / total) * CIRCUMFERENCE_UNITS
    const arc: Arc = {
      key: `${i}-${segment.label}`,
      label: segment.label,
      value,
      color: segment.color,
      length,
      offset: cumulative,
    }
    cumulative += length
    return arc
  })
}
