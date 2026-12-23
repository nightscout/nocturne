/** Whether the end is before the start, both as date inputs give them. An empty date is open. */
export function endsBeforeStart(startDate: string, endDate: string): boolean {
  return Date.parse(endDate) < Date.parse(startDate);
}
