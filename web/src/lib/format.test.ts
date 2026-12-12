import { describe, expect, it } from 'vitest'
import { formatTokens } from './format'

describe('formatTokens', () => {
  it('picks a readable unit', () => {
    expect(formatTokens(812)).toBe('812')
    expect(formatTokens(4157)).toBe('4,2 bin')
    expect(formatTokens(1_350_000)).toBe('1,35 milyon')
  })
})
