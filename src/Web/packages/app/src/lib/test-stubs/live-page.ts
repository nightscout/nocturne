import { onTestFinished } from "vitest";
import { page } from "./app-state";
import { reactiveFields } from "./reactive-fields.svelte";

const NAMES = ["url", "shallow", "state", "data"] as const;

/**
 * Opens `address` on a page that is reactive, as the router's own is, until the test ends. Then the
 * page is as it was.
 */
export function livePage(address: string, data: Record<string, unknown> = page.data): void {
  const before = Object.getOwnPropertyDescriptors(page);
  const live = reactiveFields({ url: new URL(address), shallow: null, state: {}, data });
  for (const name of NAMES) {
    Object.defineProperty(page, name, {
      get: () => live[name],
      set: (value) => Object.assign(live, { [name]: value }),
      configurable: true,
      enumerable: true,
    });
  }
  onTestFinished(() => {
    for (const name of NAMES) Object.defineProperty(page, name, before[name]);
  });
}

/**
 * What a reload of the page data does: a new `page.url` from the address of the last navigation,
 * with `page.shallow` kept.
 */
export function reloadPageData(): void {
  page.url = new URL(page.url.href);
}

/** The address that the browser shows. */
export const addressShown = (): URL => page.shallow?.url ?? page.url;
