import { describe, expect, it } from 'vitest'
import { confidencePercent, incidentCode, padNumber } from './pad-number'
import { selectOpenIncidents } from './incidents'
import type { IncidentSummary } from '../api/types'

describe('padNumber', () => {
  it('pads to four digits by default', () => {
    expect(padNumber(42)).toBe('0042')
    expect(padNumber(12345)).toBe('12345')
  })

  it('honours a custom width', () => {
    expect(padNumber(7, 2)).toBe('07')
  })
})

describe('incidentCode', () => {
  it('formats INC numbers', () => {
    expect(incidentCode(1)).toBe('INC-0001')
  })
})

describe('confidencePercent', () => {
  it('rounds the 0-1 confidence to a whole percent', () => {
    expect(confidencePercent(0.874)).toBe('87%')
    expect(confidencePercent(0)).toBe('0%')
    expect(confidencePercent(1)).toBe('100%')
  })
})

function incident(overrides: Partial<IncidentSummary>): IncidentSummary {
  return {
    id: overrides.id ?? 'id',
    number: overrides.number ?? 1,
    status: overrides.status ?? 'open',
    title: overrides.title ?? 'Başlık',
    team: 'odeme',
    services: [],
    severity: 'info',
    createdAt: overrides.createdAt ?? '2026-12-12T10:00:00Z',
    updatedAt: '2026-12-12T10:00:00Z',
    latestAnalysis: null,
  }
}

describe('selectOpenIncidents', () => {
  it('keeps open, analyzing and mitigating incidents, newest first', () => {
    const result = selectOpenIncidents([
      incident({ id: 'old', createdAt: '2026-12-10T10:00:00Z', status: 'analyzing' }),
      incident({ id: 'done', status: 'resolved' }),
      incident({ id: 'new', createdAt: '2026-12-12T10:00:00Z', status: 'open' }),
      incident({ id: 'mid', createdAt: '2026-12-11T10:00:00Z', status: 'mitigating' }),
    ])

    expect(result.map((item) => item.id)).toEqual(['new', 'mid', 'old'])
  })
})
