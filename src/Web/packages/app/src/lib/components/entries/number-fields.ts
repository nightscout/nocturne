import { tick } from "svelte";
import type { Attachment } from "svelte/attachments";

export interface RangedField {
  label: string;
  min: string;
  max: string;
}

export interface NumberFields {
  /** The labels of the fields whose text the browser cannot read. */
  unreadable: string[];
  /** The fields a person gave a number outside `min` and `max`. */
  outOfRange: RangedField[];
  /** The labels of the `data-whole` fields a person gave a fraction. */
  fractions: string[];
  /** Whether a person typed in one of the fields and has not left it yet. */
  typing: boolean;
}

/**
 * Reports the number fields in an element that hold what cannot be saved: text the browser cannot
 * read, such as "2e", or "2,5" where it does not take a comma, a number out of range, and a
 * fraction in a `data-whole` field. A field the browser cannot read binds as empty while its text
 * stays on the screen. A field that is removed no longer counts. A number not yet whole ("2.")
 * reads the same way, which is what `typing` is for.
 *
 * This is in place of the browser's own check of a form, which also refuses every number between
 * two steps of a field: 5.5 mmol/L, or a stored 2.03 U that nobody touched. For the same reason
 * only a number that was typed is checked against the range.
 */
export function numberFields(report: (fields: NumberFields) => void): Attachment<HTMLElement> {
  return (element) => {
    const none: NumberFields = { unreadable: [], outOfRange: [], fractions: [], typing: false };
    const labelOf = (input: HTMLInputElement) => input.labels?.[0]?.textContent?.trim() ?? "";
    const typedIn = new WeakSet<EventTarget>();
    let last = JSON.stringify(none);
    let edited: EventTarget | null = null;

    const read = () => {
      const inputs = [...element.querySelectorAll<HTMLInputElement>('input[type="number"]')];
      const typed = inputs.filter((input) => typedIn.has(input));
      const fields: NumberFields = {
        unreadable: inputs.filter((input) => input.validity.badInput).map(labelOf),
        outOfRange: typed
          .filter(({ validity }) => validity.rangeUnderflow || validity.rangeOverflow)
          .map((input) => ({ label: labelOf(input), min: input.min, max: input.max })),
        fractions: typed
          .filter((input) => "whole" in input.dataset && !Number.isInteger(Number(input.value)))
          .map(labelOf),
        typing: inputs.some((input) => input === edited && input === document.activeElement),
      };
      const next = JSON.stringify(fields);
      if (next === last) return;
      last = next;
      report(fields);
    };
    const onInput = (event: Event) => {
      edited = event.target;
      if (event.target) typedIn.add(event.target);
      read();
    };
    const onLeave = () => {
      edited = null;
      read();
    };

    // A button such as "Scale to 30g" puts a number in a field without an input event.
    const onClick = () => void tick().then(read);

    element.addEventListener("input", onInput);
    element.addEventListener("click", onClick);
    element.addEventListener("focusout", onLeave);
    const observer = new MutationObserver(read);
    observer.observe(element, { childList: true, subtree: true });

    return () => {
      element.removeEventListener("input", onInput);
      element.removeEventListener("click", onClick);
      element.removeEventListener("focusout", onLeave);
      observer.disconnect();
      report(none);
    };
  };
}

/** The number in a field, or null when it is empty or cannot be read. Never 0 for a missing one. */
export function typedNumber(input: HTMLInputElement): number | null {
  return Number.isNaN(input.valueAsNumber) ? null : input.valueAsNumber;
}
