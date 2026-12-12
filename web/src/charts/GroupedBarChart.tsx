import * as stylex from '@stylexjs/stylex'
import { HStack } from '@astryxdesign/core/HStack'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { formatNumber } from './format'
import { niceMax } from './scale'

const VIEW_W = 640
const VIEW_H = 260
const MARGIN = { left: 16, right: 16, top: 28, bottom: 48 }
const PLOT_W = VIEW_W - MARGIN.left - MARGIN.right
const BASE_Y = VIEW_H - MARGIN.bottom
const PLOT_H = BASE_Y - MARGIN.top
const BAR_W = 22
const BAR_GAP = 4
const LABEL_LINE_H = 14

const styles = stylex.create({
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
  },
  valueText: {
    fontSize: '0.6875rem',
    fontWeight: 600,
    fill: 'var(--color-text-primary)',
  },
  axisText: {
    fontSize: '0.75rem',
    fill: 'var(--color-text-secondary)',
  },
  swatch: {
    width: '0.75rem',
    height: '0.75rem',
    display: 'block',
    flexShrink: 0,
  },
})

export interface GroupedBarChartProps {
  labels: string[]
  seriesA: number[]
  seriesB: number[]
  nameA: string
  nameB: string
  colorA: string
  colorB: string
  ariaLabel: string
}

export function GroupedBarChart({
  labels,
  seriesA,
  seriesB,
  nameA,
  nameB,
  colorA,
  colorB,
  ariaLabel,
}: GroupedBarChartProps) {
  const count = labels.length
  const top = niceMax([...seriesA, ...seriesB])
  const groupW = count > 0 ? PLOT_W / count : PLOT_W
  const heightOf = (value: number) => (value / top) * PLOT_H

  return (
    <VStack gap={2}>
      <HStack gap={4} align="center">
        <LegendItem color={colorA} label={nameA} />
        <LegendItem color={colorB} label={nameB} />
      </HStack>
      <svg
        {...stylex.props(styles.svg)}
        viewBox={`0 0 ${VIEW_W} ${VIEW_H}`}
        role="img"
        aria-label={ariaLabel}
      >
        <line
          x1={MARGIN.left}
          x2={VIEW_W - MARGIN.right}
          y1={BASE_Y}
          y2={BASE_Y}
          stroke="var(--color-border)"
          strokeWidth={1}
        />
        {labels.map((label, i) => {
          const a = seriesA[i] ?? 0
          const b = seriesB[i] ?? 0
          const cx = MARGIN.left + groupW * (i + 0.5)
          const heightA = heightOf(a)
          const heightB = heightOf(b)
          const barAX = cx - BAR_GAP / 2 - BAR_W
          const barBX = cx + BAR_GAP / 2
          const lines = splitLabel(label)
          return (
            <g key={`${i}-${label}`}>
              <title>{`${label}: ${nameA} ${formatNumber(a, 0)}, ${nameB} ${formatNumber(b, 0)}`}</title>
              <rect x={barAX} y={BASE_Y - heightA} width={BAR_W} height={heightA} fill={colorA} />
              <rect x={barBX} y={BASE_Y - heightB} width={BAR_W} height={heightB} fill={colorB} />
              <text
                x={barAX + BAR_W / 2}
                y={BASE_Y - heightA - 6}
                textAnchor="middle"
                {...stylex.props(styles.valueText)}
              >
                {formatNumber(a, 0)}
              </text>
              <text x={cx} y={BASE_Y + 18} textAnchor="middle" {...stylex.props(styles.axisText)}>
                {lines.map((line, k) => (
                  <tspan key={k} x={cx} dy={k === 0 ? 0 : LABEL_LINE_H}>
                    {line}
                  </tspan>
                ))}
              </text>
            </g>
          )
        })}
      </svg>
    </VStack>
  )
}

function LegendItem({ color, label }: { color: string; label: string }) {
  return (
    <HStack gap={1} align="center">
      <svg {...stylex.props(styles.swatch)} viewBox="0 0 10 10" aria-hidden="true" focusable="false">
        <rect width="10" height="10" rx="2" fill={color} />
      </svg>
      <Text size="sm">{label}</Text>
    </HStack>
  )
}

// "43. hafta" -> ["43.", "hafta"] so long week labels wrap onto two lines.
function splitLabel(label: string): string[] {
  const idx = label.lastIndexOf(' ')
  if (idx <= 0) return [label]
  return [label.slice(0, idx), label.slice(idx + 1)]
}
