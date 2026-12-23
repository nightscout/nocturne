import type { Attachment } from "svelte/attachments";

export interface NumberFields {
  /** The labels of the fields whose text the browser cannot read. */
  unreadable: string[];
  /** Whether a person typed in one of the fields and has not left it yet. */
  typing: boolean;
}

/**
 * Reports the number fields in an element whose text the browser cannot read, such as "2e", or
 * "2,5" where it does not take a comma. Such a field binds as empty while its text stays on the
 * screen. A field that is removed no longer counts. A number not yet whole ("2.") reads the same
 * way, which is what `typing` is for.
 */
export function unreadableNumbers(report: (fields: NumberFields) => void): Attachment<HTMLElement> {
  return (element) => {
    const none: NumberFields = { unreadable: [], typing: false };
    let last = JSON.stringify(none);
    let edited: EventTarget | null = null;

    const read = () => {
      const inputs = [...element.querySelectorAll<HTMLInputElement>('input[type="number"]')];
      const fields: NumberFields = {
        unreadable: inputs
          .filter((input) => input.validity.badInput)
          .map((input) => input.labels?.[0]?.textContent?.trim() ?? ""),
        typing: inputs.some((input) => input === edited && input === document.activeElement),
      };
      const next = JSON.stringify(fields);
      if (next === last) return;
      last = next;
      report(fields);
    };
    const onInput = (event: Event) => {
      edited = event.target;
      read();
    };
    const onLeave = () => {
      edited = null;
      read();
    };

    element.addEventListener("input", onInput);
    element.addEventListener("focusout", onLeave);
    const observer = new MutationObserver(read);
    observer.observe(element, { childList: true, subtree: true });

    return () => {
      element.removeEventListener("input", onInput);
      element.removeEventListener("focusout", onLeave);
      observer.disconnect();
      report(none);
    };
  };
}
