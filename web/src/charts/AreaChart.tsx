import { useState, type KeyboardEvent, type PointerEvent } from 'react'
import * as stylex from '@stylexjs/stylex'
import { formatNumber } from './format'
import { clamp, niceMax } from './scale'

const VIEW_W = 600
const VIEW_H = 220
const MARGIN = { left: 56, right: 16, top: 12, bottom: 30 }
const PLOT_W = VIEW_W - MARGIN.left - MARGIN.right
const PLOT_H = VIEW_H - MARGIN.top - MARGIN.bottom
const BASE_Y = MARGIN.top + PLOT_H
const GRID_COUNT = 5
const DEFAULT_TICKS = [0, 6, 12, 18, 23]
const TOOLTIP_H = 26
const TOOLTIP_CHAR_W = 7
const TOOLTIP_PAD_X = 8
const TOOLTIP_OFFSET = 10

const styles = stylex.create({
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
    outlineStyle: 'none',
    ':focus-visible': {
      outlineStyle: 'solid',
      outlineWidth: '0.1875rem',
      outlineColor: 'var(--color-accent)',
      outlineOffset: '0.125rem',
    },
  },
  axis: {
    fontSize: '0.6875rem',
    fill: 'var(--color-text-secondary)',
  },
  tooltipText: {
    fontSize: '0.75rem',
    fontWeight: 600,
    fill: 'var(--color-text-primary)',
  },
})

export interface AreaChartProps {
  values: number[]
  label: string
  color: string
  unit: string
  /** One label per value. */
  xLabels: string[]
  /** Indexes that receive an x tick label. Defaults to [0, 6, 12, 18, 23] clipped to length. */
  tickIndexes?: number[]
  decimals?: number
}

export function AreaChart({
  values,
  label,
  color,
  unit,
  xLabels,
  tickIndexes,
  decimals = 1,
}: AreaChartProps) {
  const [active, setActive] = useState<number | null>(null)
  const count = values.length
  const top = niceMax(values)
  const xAt = (i: number) =>
    count <= 1 ? MARGIN.left + PLOT_W / 2 : MARGIN.left + (i * PLOT_W) / (count - 1)
  const yAt = (value: number) => BASE_Y - (value / top) * PLOT_H
  const ticks = (tickIndexes ?? DEFAULT_TICKS).filter((i) => i >= 0 && i < count)

  function handleKeyDown(event: KeyboardEvent<SVGSVGElement>) {
    if (count === 0) return
    const last = count - 1
    let next: number | null
    switch (event.key) {
      case 'ArrowRight':
        next = active === null ? 0 : clamp(active + 1, 0, last)
        break
      case 'ArrowLeft':
        next = active === null ? 0 : clamp(active - 1, 0, last)
        break
      case 'Home':
        next = 0
        break
      case 'End':
        next = last
        break
      case 'Escape':
        next = null
        break
      default:
        return
    }
    event.preventDefault()
    setActive(next)
  }

  function handlePointerMove(event: PointerEvent<SVGSVGElement>) {
    const rect = event.currentTarget.getBoundingClientRect()
    if (count === 0 || rect.width === 0) return
    const x = ((event.clientX - rect.left) / rect.width) * VIEW_W
    const ratio = (x - MARGIN.left) / PLOT_W
    setActive(clamp(Math.round(ratio * (count - 1)), 0, count - 1))
  }

  const linePoints = values.map((value, i) => `${xAt(i).toFixed(2)},${yAt(value).toFixed(2)}`)
  const linePath = linePoints.length > 0 ? `M${linePoints.join(' L')}` : ''
  const areaPath =
    count > 0
      ? `${linePath} L${xAt(count - 1).toFixed(2)},${BASE_Y} L${xAt(0).toFixed(2)},${BASE_Y} Z`
      : ''

  return (
    <svg
      {...stylex.props(styles.svg)}
      viewBox={`0 0 ${VIEW_W} ${VIEW_H}`}
      role="group"
      aria-label={label}
      tabIndex={0}
      onKeyDown={handleKeyDown}
      onPointerMove={handlePointerMove}
      onPointerLeave={() => setActive(null)}
      onBlur={() => setActive(null)}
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
            <text x={MARGIN.left - 8} y={y} textAnchor="end" dominantBaseline="middle" {...stylex.props(styles.axis)}>
              {formatNumber(top * (1 - fraction), decimals)}
            </text>
          </g>
        )
      })}

      {areaPath && <path d={areaPath} fill={color} fillOpacity={0.18} />}
      {linePath && <path d={linePath} fill="none" stroke={color} strokeWidth={2.5} strokeLinejoin="round" />}

      {ticks.map((i) => (
        <text key={i} x={xAt(i)} y={BASE_Y + 18} textAnchor="middle" {...stylex.props(styles.axis)}>
          {xLabels[i]}
        </text>
      ))}

      {active !== null && count > 0 && renderTooltip(active)}
    </svg>
  )

  function renderTooltip(index: number) {
    const x = xAt(index)
    const y = yAt(values[index])
    const text = `${xLabels[index]} · ${formatNumber(values[index], decimals)}${unit}`
    const boxW = text.length * TOOLTIP_CHAR_W + TOOLTIP_PAD_X * 2
    const flipLeft = x + TOOLTIP_OFFSET + boxW > VIEW_W - MARGIN.right
    const boxX = flipLeft ? x - TOOLTIP_OFFSET - boxW : x + TOOLTIP_OFFSET
    const boxY = clamp(y - TOOLTIP_H - TOOLTIP_OFFSET, MARGIN.top, BASE_Y - TOOLTIP_H)
    return (
      <g pointerEvents="none">
        <circle cx={x} cy={y} r={5} fill="var(--color-background-card)" stroke={color} strokeWidth={2.5} />
        <rect
          x={boxX}
          y={boxY}
          width={boxW}
          height={TOOLTIP_H}
          rx={4}
          fill="var(--color-background-card)"
          stroke="var(--color-border)"
          strokeWidth={1}
        />
        <text
          x={boxX + TOOLTIP_PAD_X}
          y={boxY + TOOLTIP_H / 2}
          dominantBaseline="middle"
          {...stylex.props(styles.tooltipText)}
        >
          {text}
        </text>
      </g>
    )
  }
}
