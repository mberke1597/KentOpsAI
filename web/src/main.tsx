import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { BrowserRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { Theme } from '@astryxdesign/core/theme'
import { InternationalizationProvider } from '@astryxdesign/core/i18n'
import trTR from '@astryxdesign/core/locales/tr-TR.generated.js'
import { neutralTheme } from '@astryxdesign/theme-neutral/built'
import './index.css'
import App from './App.tsx'

if (import.meta.env.DEV) {
  // StyleX dev CSS + HMR runtime from @stylexjs/unplugin.
  import('virtual:stylex:runtime')
}

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      // Realtime events invalidate queries; avoid refetch storms on window focus.
      refetchOnWindowFocus: false,
      retry: 1,
    },
  },
})

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <Theme theme={neutralTheme} mode="system">
        <InternationalizationProvider locale="tr-TR" messages={{ 'tr-TR': trTR }}>
          <BrowserRouter>
            <App />
          </BrowserRouter>
        </InternationalizationProvider>
      </Theme>
    </QueryClientProvider>
  </StrictMode>,
)
