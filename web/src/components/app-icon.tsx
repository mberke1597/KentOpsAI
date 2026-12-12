import * as stylex from '@stylexjs/stylex'
import { Center } from '@astryxdesign/core/Center'
import { Text } from '@astryxdesign/core/Text'
import type { AppId } from '../lib/apps'

const solid = stylex.create({
  ispark: { backgroundColor: 'var(--kentops-app-ispark-solid)' },
  istanbulkart: { backgroundColor: 'var(--kentops-app-istanbulkart-solid)' },
  metro: { backgroundColor: 'var(--kentops-app-metro-solid)' },
  trafik: { backgroundColor: 'var(--kentops-app-trafik-solid)' },
  odeme: { backgroundColor: 'var(--kentops-app-odeme-solid)' },
})

/** Solid app color as a stylex style (card backgrounds, round icons). */
export const appSolid = solid

/** Chart color of an app (lighter in dark mode), as a CSS value for SVG props. */
export const appChartColor = (id: AppId) => `var(--kentops-app-${id}-chart)`

const sizes = stylex.create({
  md: { width: '2.5rem', height: '2.5rem', borderRadius: '50%', flexShrink: 0, color: 'var(--kentops-on-solid)' },
  sm: { width: '2.125rem', height: '2.125rem', borderRadius: '50%', flexShrink: 0, color: 'var(--kentops-on-solid)' },
  lg: { width: '3.5rem', height: '3.5rem', borderRadius: '50%', flexShrink: 0, color: 'var(--kentops-on-solid)' },
})

export function AppIcon({
  id,
  initial,
  size = 'md',
}: {
  id: AppId
  initial: string
  size?: 'sm' | 'md' | 'lg'
}) {
  return (
    <Center xstyle={[sizes[size], solid[id]]}>
      <Text type="inherit" weight="bold" size={size === 'lg' ? 'xl' : 'base'}>
        {initial}
      </Text>
    </Center>
  )
}
