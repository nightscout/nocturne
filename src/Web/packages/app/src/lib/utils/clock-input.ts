import { fromAbsolute, parseDateTime, toCalendarDateTime } from "@internationalized/date";

const MINUTE = "yyyy-mm-ddThh:mm".length;

/**
 * The value of a `datetime-local` input for an instant, on the clock of `timeZone`, or of the
 * viewer when absent. The value carries no offset, so {@link clockInputMills} must read it back in
 * the same zone, or a save moves the record.
 */
export function clockInputValue(mills: number, timeZone?: string): string {
  if (timeZone === undefined) {
    const at = new Date(mills);
    const two = (part: number) => String(part).padStart(2, "0");
    return `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())}T${two(at.getHours())}:${two(at.getMinutes())}`;
  }
  return toCalendarDateTime(fromAbsolute(mills, timeZone)).toString().slice(0, MINUTE);
}

/** The instant a `datetime-local` value names on the clock of `timeZone`; NaN when it names none. */
export function clockInputMills(value: string, timeZone?: string): number {
  if (timeZone === undefined) return new Date(value).getTime();
  try {
    return parseDateTime(value).toDate(timeZone).getTime();
  } catch {
    return NaN;
  }
}
