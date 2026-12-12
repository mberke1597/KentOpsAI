import { describe, expect, it } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { AreaChart } from './AreaChart'

const values = [1234.5, 2000, 500]
const xLabels = ['00:00', '01:00', '02:00']

describe('AreaChart', () => {
  it('renders a labelled group with y ticks and x ticks', () => {
    render(
      <AreaChart
        values={values}
        label="Saatlik yogunluk"
        color="var(--kentops-series)"
        unit=" kisi"
        xLabels={xLabels}
        tickIndexes={[0, 2]}
      />,
    )
    expect(screen.getByRole('group', { name: 'Saatlik yogunluk' })).toBeInTheDocument()
    expect(screen.getByText('00:00')).toBeInTheDocument()
    expect(screen.getByText('02:00')).toBeInTheDocument()
    expect(screen.queryByText('01:00')).not.toBeInTheDocument()
  })

  it('formats tick values with Turkish number formatting', () => {
    render(<AreaChart values={values} label="x" color="red" unit="" xLabels={xLabels} />)
    // top = 2000 * 1.15 = 2300, the top gridline label
    expect(screen.getByText('2.300,0')).toBeInTheDocument()
  })

  it('moves the tooltip with ArrowRight and clears it on Escape', () => {
    render(<AreaChart values={values} label="x" color="red" unit="°C" xLabels={xLabels} />)
    const group = screen.getByRole('group', { name: 'x' })

    fireEvent.keyDown(group, { key: 'ArrowRight' })
    expect(screen.getByText('00:00 · 1.234,5°C')).toBeInTheDocument()

    fireEvent.keyDown(group, { key: 'ArrowRight' })
    expect(screen.getByText('01:00 · 2.000,0°C')).toBeInTheDocument()
    expect(screen.queryByText('00:00 · 1.234,5°C')).not.toBeInTheDocument()

    fireEvent.keyDown(group, { key: 'End' })
    expect(screen.getByText('02:00 · 500,0°C')).toBeInTheDocument()

    fireEvent.keyDown(group, { key: 'Escape' })
    expect(screen.queryByText(/02:00 ·/)).not.toBeInTheDocument()
  })
})
