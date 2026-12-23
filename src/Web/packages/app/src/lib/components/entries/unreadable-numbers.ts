import type { Attachment } from "svelte/attachments";

/**
 * Reports the labels of the number fields in an element whose text the browser cannot read, such as
 * "2e", or "2,5" where it does not take a comma. Such a field binds as empty while its text stays
 * on the screen. A field that is removed no longer counts.
 */
export function unreadableNumbers(report: (labels: string[]) => void): Attachment<HTMLElement> {
  return (element) => {
    let last = "[]";

    const read = () => {
      const labels = [...element.querySelectorAll<HTMLInputElement>('input[type="number"]')]
        .filter((input) => input.validity.badInput)
        .map((input) => input.labels?.[0]?.textContent?.trim() ?? "");
      const next = JSON.stringify(labels);
      if (next === last) return;
      last = next;
      report(labels);
    };

    element.addEventListener("input", read);
    const observer = new MutationObserver(read);
    observer.observe(element, { childList: true, subtree: true });

    return () => {
      element.removeEventListener("input", read);
      observer.disconnect();
      report([]);
    };
  };
}
