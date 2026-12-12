import { describe, expect, it } from 'vitest'
import { render, screen } from '@testing-library/react'
import { TrendChart } from './TrendChart'

const props = {
  labels: ['Pzt', 'Sal', 'Car'],
  values: [10, 1234.5, 1500],
  unit: '%',
  decimals: 1,
  ariaLabel: 'Haftalik trend',
}

describe('TrendChart', () => {
  it('renders a labelled image with an x label per point', () => {
    render(<TrendChart {...props} />)
    expect(screen.getByRole('img', { name: 'Haftalik trend' })).toBeInTheDocument()
    expect(screen.getByText('Pzt')).toBeInTheDocument()
    expect(screen.getByText('Sal')).toBeInTheDocument()
    expect(screen.getByText('Car')).toBeInTheDocument()
  })

  it('adds a title per point with the formatted value', () => {
    const { container } = render(<TrendChart {...props} />)
    const titles = Array.from(container.querySelectorAll('title')).map((t) => t.textContent)
    expect(titles).toEqual(['Pzt: 10,0%', 'Sal: 1.234,5%', 'Car: 1.500,0%'])
  })

  it('shows bold first and last value labels', () => {
    render(<TrendChart {...props} />)
    const first = screen.getByText('10,0%')
    const last = screen.getByText('1.500,0%')
    expect(first.tagName.toLowerCase()).toBe('text')
    expect(last.tagName.toLowerCase()).toBe('text')
  })
})
