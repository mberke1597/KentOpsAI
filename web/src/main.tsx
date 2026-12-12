import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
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

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <Theme theme={neutralTheme} mode="system">
      <InternationalizationProvider locale="tr-TR" messages={{ 'tr-TR': trTR }}>
        <App />
      </InternationalizationProvider>
    </Theme>
  </StrictMode>,
)
