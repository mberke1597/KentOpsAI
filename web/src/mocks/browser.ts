import { setupWorker } from 'msw/browser'
import { handlers } from './handlers'

/** Starts the mock service worker; SignalR is not mocked (the hub shows "Bağlantı yok"). */
export function startMocks() {
  return setupWorker(...handlers).start({ onUnhandledFrame: 'bypass', quiet: true })
}
