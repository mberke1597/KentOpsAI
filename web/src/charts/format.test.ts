import { describe, expect, it } from 'vitest'
import { formatNumber } from './format'

describe('formatNumber', () => {
  it('uses Turkish separators with one decimal by default', () => {
    expect(formatNumber(1234.5)).toBe('1.234,5')
  })

  it('respects the decimals argument', () => {
    expect(formatNumber(1234, 0)).toBe('1.234')
    expect(formatNumber(2, 2)).toBe('2,00')
  })
})
