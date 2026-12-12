import { describe, expect, it } from 'vitest'
import { render, screen } from '@testing-library/react'
import { DonutChart } from './DonutChart'

const segments = [
  { label: 'Acil', value: 30, color: 'var(--kentops-critical)' },
  { label: 'Uyari', value: 50, color: 'var(--kentops-warning)' },
  { label: 'Bilgi', value: 20, color: 'var(--kentops-series)' },
]

describe('DonutChart', () => {
  it('renders a labelled image with centre text', () => {
    render(
      <DonutChart
        segments={segments}
        centerValue="100"
        centerLabel="toplam"
        ariaLabel="Olay dagilimi"
      />,
    )
    expect(screen.getByRole('img', { name: 'Olay dagilimi' })).toBeInTheDocument()
    expect(screen.getByText('100')).toBeInTheDocument()
    expect(screen.getByText('toplam')).toBeInTheDocument()
  })

  it('makes the segment dash lengths sum to 100', () => {
    const { container } = render(
      <DonutChart segments={segments} centerValue="100" centerLabel="toplam" ariaLabel="x" />,
    )
    const dashes = Array.from(container.querySelectorAll('circle[stroke-dasharray]'))
    expect(dashes).toHaveLength(segments.length)
    const sum = dashes.reduce(
      (total, circle) => total + Number.parseFloat(circle.getAttribute('stroke-dasharray') ?? '0'),
      0,
    )
    expect(sum).toBeCloseTo(100, 6)
  })

  it('renders no arcs when every value is zero', () => {
    const { container } = render(
      <DonutChart
        segments={[{ label: 'Bos', value: 0, color: 'red' }]}
        centerValue="0"
        centerLabel="toplam"
        ariaLabel="x"
      />,
    )
    expect(container.querySelectorAll('circle[stroke-dasharray]')).toHaveLength(0)
  })
})
