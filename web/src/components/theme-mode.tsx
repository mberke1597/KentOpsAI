import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react'
import { Theme } from '@astryxdesign/core/theme'
import { kentopsTheme } from '../themes/kentops/kentops'
import '../themes/kentops/kentops.css'

export type ThemeChoice = 'light' | 'dark'
const STORAGE_KEY = 'kentops-theme'

function readStored(): ThemeChoice | 'system' {
  try {
    const value = localStorage.getItem(STORAGE_KEY)
    return value === 'light' || value === 'dark' ? value : 'system'
  } catch {
    return 'system'
  }
}

interface ThemeModeValue {
  /** The user's saved choice, or null when following the OS. */
  choice: ThemeChoice | null
  setChoice: (choice: ThemeChoice) => void
}

const ThemeModeContext = createContext<ThemeModeValue>({ choice: null, setChoice: () => undefined })

export const useThemeChoice = () => useContext(ThemeModeContext)

/** Wraps the app in the KentOps Astryx theme; light, dark or system (default). */
export function ThemeModeProvider({ children }: { children: ReactNode }) {
  const [stored, setStored] = useState<ThemeChoice | 'system'>(readStored)
  const setChoice = useCallback((choice: ThemeChoice) => {
    try {
      localStorage.setItem(STORAGE_KEY, choice)
    } catch {
      // Private mode: the choice just lasts for this visit.
    }
    setStored(choice)
  }, [])
  const value = useMemo(() => ({ choice: stored === 'system' ? null : stored, setChoice }), [stored, setChoice])
  return (
    <ThemeModeContext.Provider value={value}>
      <Theme theme={kentopsTheme} mode={stored}>
        {children}
      </Theme>
    </ThemeModeContext.Provider>
  )
}
