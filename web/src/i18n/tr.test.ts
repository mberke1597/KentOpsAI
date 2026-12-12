import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'
import { tr } from './tr'

// Vitest runs from the web/ folder (npm test), so the source root is stable.
const srcDir = join(process.cwd(), 'src')

function listSourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((entry) => {
    const path = join(dir, entry)
    if (statSync(path).isDirectory()) return listSourceFiles(path)
    return /\.tsx?$/.test(entry) && !/\.test\.tsx?$/.test(entry) && path !== join(srcDir, 'i18n', 'tr.ts')
      ? [path]
      : []
  })
}

function lookup(path: string[]): unknown {
  return path.reduce<unknown>((node, key) => {
    if (typeof node === 'object' && node !== null && key in node) {
      return (node as Record<string, unknown>)[key]
    }
    return undefined
  }, tr)
}

describe('tr dictionary', () => {
  it('has a non-empty Turkish string for every key used by components', () => {
    const usedKeys = new Set<string>()
    for (const file of listSourceFiles(srcDir)) {
      const source = readFileSync(file, 'utf8')
      for (const match of source.matchAll(/\btr((?:\.[a-zA-Z]+)+)/g)) {
        usedKeys.add(match[1].slice(1))
      }
    }

    expect(usedKeys.size).toBeGreaterThan(0)
    for (const key of usedKeys) {
      const value = lookup(key.split('.'))
      if (typeof value === 'object' && value !== null) {
        // Maps indexed by a runtime value (tr.status[x]): every entry must be non-empty text.
        for (const entry of Object.values(value)) {
          expect(typeof entry, `non-text entry under "${key}"`).toBe('string')
        }
        continue
      }
      expect(typeof value, `missing tr key "${key}"`).toBe('string')
      expect((value as string).trim().length, `empty tr key "${key}"`).toBeGreaterThan(0)
    }
  })
})
