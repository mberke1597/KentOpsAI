import * as stylex from '@stylexjs/stylex'
import { Center } from '@astryxdesign/core/Center'
import { Text } from '@astryxdesign/core/Text'

const styles = stylex.create({
  tag: {
    width: '1.875rem',
    height: '1.875rem',
    borderRadius: '0.375rem',
    backgroundColor: 'var(--kentops-navy)',
    color: 'var(--kentops-on-solid)',
    flexShrink: 0,
  },
})

const codes: Record<string, string> = { Java: 'JV', '.NET (C#)': 'C#', Go: 'GO' }

/** Navy square with the language code (JV, C#, GO), as in the design's menu and group headers. */
export function LanguageTag({ language }: { language: string }) {
  return (
    <Center xstyle={styles.tag}>
      <Text type="inherit" size="2xs" weight="bold">
        {codes[language] ?? language.slice(0, 2).toUpperCase()}
      </Text>
    </Center>
  )
}
