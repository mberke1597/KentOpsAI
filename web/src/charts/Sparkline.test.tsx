import { describe, expect, it } from 'vitest'
import { render, screen } from '@testing-library/react'
import { Sparkline } from './Sparkline'

describe('Sparkline', () => {
  it('renders a labelled image with one point per value', () => {
    const { container } = render(
      <Sparkline values={[1, 3, 2, 5]} label="Son 4 gun trendi" stroke="var(--kentops-series)" />,
    )
    const img = screen.getByRole('img', { name: 'Son 4 gun trendi' })
    expect(img).toBeInTheDocument()
    const polyline = container.querySelector('polyline')
    expect(polyline?.getAttribute('points')?.split(' ')).toHaveLength(4)
    expect(polyline?.getAttribute('stroke')).toBe('var(--kentops-series)')
  })

  it('scales the minimum to the bottom pad and the maximum to the top pad', () => {
    const { container } = render(<Sparkline values={[10, 20]} label="x" />)
    const points = container.querySelector('polyline')?.getAttribute('points')?.split(' ')
    expect(points).toEqual(['4.00,52.00', '296.00,4.00'])
  })

  it('defaults the stroke to currentColor', () => {
    const { container } = render(<Sparkline values={[1, 2]} label="x" />)
    expect(container.querySelector('polyline')?.getAttribute('stroke')).toBe('currentColor')
  })
})

