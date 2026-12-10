export function unitsText(value: number, digits: number): string {
  // @wc-include
  return `${value.toFixed(digits)} U`;
}

export function boundedReservoirText(units: number): string {
  // @wc-include
  return `≤ ${Number(units.toFixed(1))} U (estimate)`;
}

export function gramsText(value: number): string {
  // @wc-include
  return `${value.toFixed(1)} g`;
}

export function tempBasalRateText(value: number): string {
  // @wc-include
  return `${value.toFixed(2)} U/h`;
}

export function daysText(value: number, digits = 1): string {
  // @wc-include
  return `${value.toFixed(digits)}d`;
}

export function hoursText(value: number): string {
  if (value >= 24) return daysText(value / 24);
  // @wc-include
  return `${value.toFixed(1)}h`;
}
