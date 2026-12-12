import type { ReactNode } from 'react'
import * as stylex from '@stylexjs/stylex'
import { Card } from '@astryxdesign/core/Card'
import { Heading } from '@astryxdesign/core/Heading'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { HStack } from '@astryxdesign/core/HStack'

const styles = stylex.create({
  panel: { scrollMarginTop: '5rem', minWidth: 0 },
  accent: { borderInlineStartWidth: '0.375rem', borderInlineStartStyle: 'solid', borderInlineStartColor: 'var(--color-accent)' },
  title: {
    borderBottomWidth: '0.1875rem',
    borderBottomStyle: 'solid',
    borderBottomColor: 'var(--color-accent)',
    paddingBottom: '0.25rem',
  },
})

/** A dashboard section: one Card holding a heading, optional note and dense rows. */
export function Panel({
  id,
  title,
  note,
  endContent,
  hasAccent,
  children,
}: {
  id?: string
  title: string
  note?: string
  endContent?: ReactNode
  hasAccent?: boolean
  children: ReactNode
}) {
  return (
    <Card padding={5} xstyle={[styles.panel, hasAccent && styles.accent]} id={id}>
      <VStack gap={3}>
        <HStack gap={3} align="center" wrap="wrap">
          <Heading level={2} xstyle={styles.title}>
            {title}
          </Heading>
          {endContent}
        </HStack>
        {note ? <Text type="supporting">{note}</Text> : null}
        {children}
      </VStack>
    </Card>
  )
}
