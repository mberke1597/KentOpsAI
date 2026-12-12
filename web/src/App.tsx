import * as stylex from '@stylexjs/stylex'
import { AppShell } from '@astryxdesign/core/AppShell'
import { Heading } from '@astryxdesign/core/Heading'
import { Text } from '@astryxdesign/core/Text'
import { VStack } from '@astryxdesign/core/VStack'
import { spacingVars } from '@astryxdesign/core/theme/tokens.stylex'

const styles = stylex.create({
  intro: {
    paddingBlockStart: spacingVars['--spacing-2'],
  },
})

function App() {
  return (
    <AppShell contentPadding={6}>
      <VStack gap={1} xstyle={styles.intro}>
        <Heading level={1}>KentOps AI</Heading>
        <Text color="secondary">Yönetici paneli hazırlanıyor.</Text>
      </VStack>
    </AppShell>
  )
}

export default App
