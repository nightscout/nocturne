import { page, type ReadonlyURL } from "$app/state";

/**
 * The address that the browser shows. `replaceState` and `pushState` put the new address in
 * `page.shallow.url` and leave `page.url` as the last navigation set it. A reload of the page data,
 * and Back to the entry, make a new `page.url` from that old address. Thus code that drops, changes
 * or follows a parameter of the address reads it here: `page.url` still has a dropped parameter,
 * and lacks an added one.
 */
export const shownAddress = (): ReadonlyURL => page.shallow?.url ?? page.url;
