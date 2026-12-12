export function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value))
}

// Top of a value axis: 15% headroom above the largest value, never below 1 so
// an all-zero series still gets a usable scale.
export function niceMax(values: number[]): number {
  let max = 0
  for (const value of values) {
    if (value > max) max = value
  }
  return max > 0 ? max * 1.15 : 1
}
