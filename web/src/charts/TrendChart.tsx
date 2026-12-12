import * as stylex from '@stylexjs/stylex'
import { formatNumber } from './format'
import { niceMax } from './scale'

const VIEW_W = 600
const VIEW_H = 260
const MARGIN = { left: 56, right: 20, top: 16, bottom: 36 }
const PLOT_W = VIEW_W - MARGIN.left - MARGIN.right
const PLOT_H = VIEW_H - MARGIN.top - MARGIN.bottom
const BASE_Y = MARGIN.top + PLOT_H
const GRID_COUNT = 5
const LINE_W = 3
const POINT_R = 3
const LAST_POINT_R = 5

const styles = stylex.create({
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
  },
  axisText: {
    fontSize: '0.6875rem',
    fill: 'var(--color-text-secondary)',
  },
  valueText: {
    fontSize: '0.75rem',
    fontWeight: 700,
    fill: 'var(--color-text-primary)',
  },
})

export interface TrendChartProps {
  labels: string[]
  values: number[]
  unit: string
  decimals: number
  ariaLabel: string
  color?: string
}

export function TrendChart({
  labels,
  values,
  unit,
  decimals,
  ariaLabel,
  color = 'var(--color-accent)',
}: TrendChartProps) {
  const count = values.length
  const top = niceMax(values)
  const xAt = (i: number) =>
    count <= 1 ? MARGIN.left + PLOT_W / 2 : MARGIN.left + (i * PLOT_W) / (count - 1)
  const yAt = (value: number) => BASE_Y - (value / top) * PLOT_H
  const format = (value: number) => `${formatNumber(value, decimals)}${unit}`

  const points = values.map((value, i) => ({ x: xAt(i), y: yAt(value), value }))
  const linePath = points
    .map((p, i) => `${i === 0 ? 'M' : 'L'}${p.x.toFixed(2)},${p.y.toFixed(2)}`)
    .join(' ')
  const areaPath =
    count > 0
      ? `${linePath} L${xAt(count - 1).toFixed(2)},${BASE_Y} L${xAt(0).toFixed(2)},${BASE_Y} Z`
      : ''

  return (
    <svg
      {...stylex.props(styles.svg)}
      viewBox={`0 0 ${VIEW_W} ${VIEW_H}`}
      role="img"
      aria-label={ariaLabel}
    >
      {Array.from({ length: GRID_COUNT }, (_, k) => {
        const fraction = k / (GRID_COUNT - 1)
        const y = MARGIN.top + fraction * PLOT_H
        return (
          <g key={k}>
            <line
              x1={MARGIN.left}
              x2={VIEW_W - MARGIN.right}
              y1={y}
              y2={y}
              stroke="var(--color-border)"
              strokeWidth={1}
            />
            <text x={MARGIN.left - 8} y={y} textAnchor="end" dominantBaseline="middle" {...stylex.props(styles.axisText)}>
              {formatNumber(top * (1 - fraction), decimals)}
            </text>
          </g>
        )
      })}

      {areaPath && <path d={areaPath} fill={color} fillOpacity={0.1} />}
      {linePath && (
        <path d={linePath} fill="none" stroke={color} strokeWidth={LINE_W} strokeLinejoin="round" strokeLinecap="round" />
      )}

      {points.map((p, i) => {
        const isLast = i === count - 1
        const label = labels[i] ?? ''
        return (
          <g key={i}>
            <circle
              cx={p.x}
              cy={p.y}
              r={isLast ? LAST_POINT_R : POINT_R}
              fill={isLast ? color : 'var(--color-background-card)'}
              stroke={color}
              strokeWidth={2}
            >
              <title>{`${label}: ${format(p.value)}`}</title>
            </circle>
            <text x={p.x} y={BASE_Y + 18} textAnchor="middle" {...stylex.props(styles.axisText)}>
              {label}
            </text>
          </g>
        )
      })}

      {count > 0 && (
        <text
          x={points[0].x + 6}
          y={points[0].y - 10}
          textAnchor="start"
          {...stylex.props(styles.valueText)}
        >
          {format(points[0].value)}
        </text>
      )}
      {count > 1 && (
        <text
          x={points[count - 1].x - 6}
          y={points[count - 1].y - 10}
          textAnchor="end"
          {...stylex.props(styles.valueText)}
        >
          {format(points[count - 1].value)}
        </text>
      )}
    </svg>
  )
}
