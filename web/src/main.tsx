import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { BrowserRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LinkProvider } from '@astryxdesign/core/Link'
import { InternationalizationProvider } from '@astryxdesign/core/i18n'
import trTR from '@astryxdesign/core/locales/tr-TR.generated.js'
import './index.css'
import App from './App.tsx'
import { ThemeModeProvider } from './components/theme-mode'
import { RouterLink } from './router-link'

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

// `npm run dev` serves /bff from MSW mocks; `npm run dev:bff` talks to the real BFF (vite proxy).
async function enableMocks() {
  if (import.meta.env.DEV && import.meta.env.MODE !== 'bff') {
    const { startMocks } = await import('./mocks/browser')
    await startMocks()
  }
}

void enableMocks().then(() => {
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <QueryClientProvider client={queryClient}>
        <ThemeModeProvider>
          <InternationalizationProvider locale="tr-TR" messages={{ 'tr-TR': trTR }}>
            <BrowserRouter>
              <LinkProvider component={RouterLink}>
                <App />
              </LinkProvider>
            </BrowserRouter>
          </InternationalizationProvider>
        </ThemeModeProvider>
      </QueryClientProvider>
    </StrictMode>,
  )
})
