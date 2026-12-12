// Presentation mode: `?demo=1` turns it on, `?demo=0` off; the choice is remembered in the browser.
// Only the web app is affected: it polls the BFF every few seconds and shows a "today" view in which missing
// history is filled with simulated values (see live.ts). The top bar says so while it is on.
const KEY = 'kentops.demo'

function read(): boolean {
  try {
    const param = new URLSearchParams(globalThis.location?.search ?? '').get('demo')
    if (param === '1') globalThis.localStorage?.setItem(KEY, '1')
    if (param === '0') globalThis.localStorage?.removeItem(KEY)
    return param === '1' || (param !== '0' && globalThis.localStorage?.getItem(KEY) === '1')
  } catch {
    return false // storage blocked: stay on real data
  }
}

export const isDemo = read()

/** How often the dashboard refreshes in presentation mode. */
export const DEMO_REFRESH_MS = 3000
