/**
 * Resolves a CSS custom property (or any color expression, including light-dark()) to the concrete
 * rgb() string the browser computes for it. MapLibre paint properties cannot read CSS variables.
 */
export function cssColor(value: string, fallback = 'rgb(128, 128, 128)'): string {
  if (typeof document === 'undefined') return fallback
  const probe = document.createElement('i')
  probe.style.color = value
  probe.style.display = 'none'
  document.body.appendChild(probe)
  const resolved = getComputedStyle(probe).color
  probe.remove()
  return resolved || fallback
}
