/** The value of a `datetime-local` field for a time, to the minute, or an empty one for none. */
export function toLocalInput(time: string | Date | null | undefined): string {
  if (!time) return "";
  const date = new Date(time);
  return new Date(date.getTime() - date.getTimezoneOffset() * 60_000).toISOString().slice(0, 16);
}

/** The time a `datetime-local` field holds, or undefined for an empty or unfinished one. */
export function fromLocalInput(value: string): string | undefined {
  const date = new Date(value);
  return value === "" || isNaN(date.getTime()) ? undefined : date.toISOString();
}
