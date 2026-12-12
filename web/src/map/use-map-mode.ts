import { useEffect, useState } from 'react'
import { useThemeChoice } from '../components/theme-mode'
import type { MapMode } from './style'

const QUERY = '(prefers-color-scheme: dark)'

/** The effective light/dark mode: the user's saved choice, otherwise the OS setting. */
export function useMapMode(): MapMode {
  const { choice } = useThemeChoice()
  const [systemDark, setSystemDark] = useState(() => window.matchMedia?.(QUERY).matches ?? false)
  useEffect(() => {
    const query = window.matchMedia?.(QUERY)
    if (!query) return
    const onChange = (event: MediaQueryListEvent) => setSystemDark(event.matches)
    query.addEventListener('change', onChange)
    return () => query.removeEventListener('change', onChange)
  }, [])
  return choice ?? (systemDark ? 'dark' : 'light')
}
