/** Left-pads a non-negative integer with zeros: padNumber(42) -> "0042". */
export function padNumber(value: number, width = 4): string {
  return String(Math.trunc(value)).padStart(width, '0')
}

/** Human readable incident code: incidentCode(42) -> "INC-0042". */
export function incidentCode(number: number): string {
  return `INC-${padNumber(number)}`
}

/** Confidence in [0, 1] as a whole percent: confidencePercent(0.874) -> "87%". */
export function confidencePercent(confidence: number): string {
  return `${Math.round(confidence * 100)}%`
}
