import { navigating, page } from "$app/state";
import { shownAddress } from "#lib/navigation/shown-address.js";
import { SHOWN_ADDRESS_HEADER } from "#lib/navigation/sign-in-address.js";

type Address = Pick<URL, "pathname" | "search">;

const DATA_SUFFIX = "/__data.json";

const pathOf = ({ pathname, search }: Address): string => pathname + search;

/** Whether two addresses name one page, however each encodes its query. */
const samePage = (a: Address, b: Address): boolean =>
  a.pathname === b.pathname &&
  new URLSearchParams(a.search).toString() === new URLSearchParams(b.search).toString();

/**
 * The path and query that the browser shows, or will show, for a page that loads from `url`.
 *
 * Where `replaceState` or `pushState` changed the address ({@link shownAddress}), the router still
 * loads the page from the old one: on a reload of the page data, and on Back or Forward to the
 * entry. Each other load, also one ahead of a click, is of the address that will be shown.
 */
export function addressShownFor(url: Address): string {
  if (navigating.type === "popstate" && navigating.to) return pathOf(navigating.to.url);
  return pathOf(samePage(url, page.url) ? shownAddress() : url);
}

/** The page whose server data a request asks for, or null for each other request. */
function pageOfDataRequest(input: RequestInfo | URL): Address | null {
  const href = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
  const url = new URL(href, window.location.href);
  if (url.origin !== window.location.origin || !url.pathname.endsWith(DATA_SUFFIX)) return null;
  const search = new URLSearchParams(
    [...url.searchParams].filter(([name]) => !name.startsWith("x-sveltekit-"))
  ).toString();
  return {
    pathname: url.pathname.slice(0, -DATA_SUFFIX.length) || "/",
    search: search && `?${search}`,
  };
}

/**
 * Tells the server the address that the browser shows, where a request for page data names another
 * one, so that a redirect to sign in returns to it.
 */
export function createShownAddressFetch(originalFetch: typeof fetch): typeof fetch {
  return (input, init) => {
    const asked = pageOfDataRequest(input);
    if (!asked) return originalFetch(input, init);
    const shown = addressShownFor(asked);
    if (samePage(new URL(shown, window.location.origin), asked)) return originalFetch(input, init);
    const headers = new Headers(init?.headers);
    headers.set(SHOWN_ADDRESS_HEADER, shown);
    return originalFetch(input, { ...init, headers });
  };
}
