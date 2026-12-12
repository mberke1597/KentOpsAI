import { describe, expect, it } from 'vitest'
import { render, screen } from '@testing-library/react'
import { GroupedBarChart } from './GroupedBarChart'

const props = {
  labels: ['42. hafta', '43. hafta'],
  seriesA: [1234, 80],
  seriesB: [60, 90],
  nameA: 'Acil',
  nameB: 'Toplam',
  colorA: 'var(--kentops-critical)',
  colorB: 'var(--kentops-series)',
  ariaLabel: 'Haftalik olaylar',
}

describe('GroupedBarChart', () => {
  it('renders a labelled image and the legend', () => {
    render(<GroupedBarChart {...props} />)
    expect(screen.getByRole('img', { name: 'Haftalik olaylar' })).toBeInTheDocument()
    expect(screen.getByText('Acil')).toBeInTheDocument()
    expect(screen.getByText('Toplam')).toBeInTheDocument()
  })

  it('gives each week a title with Turkish formatted values', () => {
    const { container } = render(<GroupedBarChart {...props} />)
    const titles = Array.from(container.querySelectorAll('title')).map((t) => t.textContent)
    expect(titles).toEqual([
      '42. hafta: Acil 1.234, Toplam 60',
      '43. hafta: Acil 80, Toplam 90',
    ])
  })

  it('wraps a multi-word week label onto two tspans', () => {
    const { container } = render(<GroupedBarChart {...props} />)
    const tspans = Array.from(container.querySelectorAll('tspan')).map((t) => t.textContent)
    expect(tspans).toEqual(['42.', 'hafta', '43.', 'hafta'])
  })
})
