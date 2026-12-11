/**
 * A stored value as a draft opens with it, and the pair that lets a save send it back untouched:
 * where the field's unit cannot hold the stored value exactly, `opened` keeps both, so a value the
 * reader does not change is not converted there and back.
 */
export interface Opened {
  stored: number;
  shown: number;
}

export function opening(stored: number, shown: number): { value: number; opened?: Opened } {
  return shown === stored ? { value: shown } : { value: shown, opened: { stored, shown } };
}

/**
 * The value to send: the stored one while the field still holds what it opened with, else `convert`
 * of what it holds.
 */
export function sentBack(
  value: number,
  opened: Opened | undefined,
  convert: (value: number) => number
): number {
  return opened && value === opened.shown ? opened.stored : convert(value);
}
