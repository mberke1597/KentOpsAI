import { HStack } from '@astryxdesign/core/HStack'
import { StatusDot } from '@astryxdesign/core/StatusDot'
import { Text } from '@astryxdesign/core/Text'
import type { ServiceStatus } from '../api/types'
import { dash } from '../i18n/dash'

const variant = { ok: 'success', warn: 'warning', bad: 'error' } as const satisfies Record<
  ServiceStatus,
  'success' | 'warning' | 'error'
>

/** StatusDot + word: status is never conveyed by color alone. */
export function HealthLabel({ health, label }: { health: ServiceStatus; label?: string }) {
  const text = label ?? dash.status.health[health]
  return (
    <HStack gap={1} align="center">
      <StatusDot variant={variant[health]} label={text} />
      <Text type="supporting" weight="medium">
        {text}
      </Text>
    </HStack>
  )
}
