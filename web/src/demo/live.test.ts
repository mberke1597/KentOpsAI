import { describe, expect, it } from 'vitest'
import { alarmStats, services } from '../mocks/data'
import { demoAlarms, demoServices } from './live'

const now = Date.parse('2026-12-13T09:30:00Z')

describe('demo view', () => {
  it('gives every service a full day ending now, even without real history', () => {
    const empty = services.map((s) => ({
      ...s,
      availability: { percent30d: 0, daily: [] },
      errorRate: { ...s.errorRate, now: 0, hourly: [] },
    }))
    for (const s of demoServices(empty, now)) {
      expect(s.availability.daily).toHaveLength(24)
      expect(s.errorRate.hourly).toHaveLength(24)
      expect(s.errorRate.hourly[23]!.ts).toBe(new Date(now).toISOString())
      expect(s.availability.percent30d).toBeGreaterThan(90)
      expect(s.availability.percent30d).toBeLessThanOrEqual(100)
    }
  })

  it('moves between refreshes', () => {
    const a = demoServices(services, now).map((s) => s.errorRate.now)
    const b = demoServices(services, now + 3000).map((s) => s.errorRate.now)
    expect(a).not.toEqual(b)
  })

  it('keeps the real open alarms and adds up', () => {
    const { thisWeek } = demoAlarms(alarmStats, now)
    expect(thisWeek.open).toBe(alarmStats.thisWeek.open)
    expect(thisWeek.closedByAi + thisWeek.closedByTeam + thisWeek.open).toBe(thisWeek.opened)
  })
})
