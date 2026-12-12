import * as stylex from '@stylexjs/stylex'

const VIEW_W = 300
const VIEW_H = 56
const PAD = 4

const styles = stylex.create({
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
  },
})

export interface SparklineProps {
  values: number[]
  label: string
  stroke?: string
}

export function Sparkline({ values, label, stroke = 'currentColor' }: SparklineProps) {
  return (
    <svg
      {...stylex.props(styles.svg)}
      viewBox={`0 0 ${VIEW_W} ${VIEW_H}`}
      preserveAspectRatio="none"
      role="img"
      aria-label={label}
    >
      <polyline
        points={toPoints(values)}
        fill="none"
        stroke={stroke}
        strokeWidth={2.2}
        vectorEffect="non-scaling-stroke"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
    </svg>
  )
}

function toPoints(values: number[]): string {
  if (values.length === 0) return ''
  const min = Math.min(...values)
  const max = Math.max(...values)
  const flat = max === min
  const usableW = VIEW_W - PAD * 2
  const usableH = VIEW_H - PAD * 2

  return values
    .map((value, i) => {
      const x = values.length === 1 ? VIEW_W / 2 : PAD + (i * usableW) / (values.length - 1)
      const y = flat ? VIEW_H / 2 : VIEW_H - PAD - ((value - min) / (max - min)) * usableH
      return `${x.toFixed(2)},${y.toFixed(2)}`
    })
    .join(' ')
}
