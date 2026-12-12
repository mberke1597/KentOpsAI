import { defineTheme } from '@astryxdesign/core/theme'
import { neutralTheme } from '@astryxdesign/theme-neutral/built'

/** The color modes KentOps draws. */
export const colorModes = ['light', 'dark'] as const

// Kurum kırmızısı üst çubuk, lacivert profil; her uygulamanın bir rengi (açık, koyu) var.
// Uygulama renkleri: -solid kart zemini (iki kipte aynı, beyaz yazı okunur),
// -chart grafik çizgisi (koyu kipte açılır).
export const kentopsTheme = defineTheme({
  name: 'kentops',
  extends: neutralTheme,
  color: { accent: ['#ba0c2f', '#ff8fa3'], neutralStyle: 'neutral' },
  tokens: {
    '--color-background-body': ['#f3f3f6', '#15141a'],
    '--color-background-card': ['#ffffff', '#1f1e26'],
    '--color-background-surface': ['#ffffff', '#1f1e26'],
    '--color-border': ['#e6e6ec', '#302f3a'],
  },
  components: {
    // Kurum kırmızısı üst çubuk.
    'top-nav': {
      base: { backgroundColor: 'var(--kentops-bar)', color: 'var(--kentops-on-bar)' },
    },
  },
  localTokens: {
    '--kentops-bar': '#ba0c2f',
    '--kentops-on-bar': '#ffffff',
    '--kentops-navy': '#1d3557',
    '--kentops-tint': ['#fbe9ec', '#36191f'],
    '--kentops-series': ['#1d3557', '#8fb3e0'],
    '--kentops-series-2': ['#2a6f97', '#6fb7d9'],
    '--kentops-ok': ['#2e7d32', '#81c784'],
    '--kentops-warn': ['#b26a00', '#ffb74d'],
    '--kentops-bad': ['#c62828', '#ef9a9a'],
    '--kentops-bad-solid': '#e53935',
    '--kentops-sev-high': '#c62828',
    '--kentops-sev-mid': '#ef6c00',
    '--kentops-on-solid': '#ffffff',
    '--kentops-up-bg': ['#e8f5e9', '#18301b'],
    '--kentops-part-bg': ['#fff3e0', '#3a2a0e'],
    '--kentops-down-bg': ['#fdecea', '#3d1717'],
    '--kentops-tile-1': '#1d3557',
    '--kentops-tile-2': '#2a6f97',
    '--kentops-tile-3': '#44546a',
    '--kentops-tile-4': '#6b4f8a',
    '--kentops-app-ispark-solid': '#2f7d6d',
    '--kentops-app-ispark-chart': ['#2f7d6d', '#6fc7b2'],
    '--kentops-app-istanbulkart-solid': '#2a6f97',
    '--kentops-app-istanbulkart-chart': ['#2a6f97', '#6fb7d9'],
    '--kentops-app-metro-solid': '#1d3557',
    '--kentops-app-metro-chart': ['#1d3557', '#8fb3e0'],
    '--kentops-app-trafik-solid': '#44546a',
    '--kentops-app-trafik-chart': ['#44546a', '#9fb0c7'],
    '--kentops-app-odeme-solid': '#6b4f8a',
    '--kentops-app-odeme-chart': ['#6b4f8a', '#b9a2dd'],
  },
})
