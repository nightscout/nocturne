/**
 * The reserved host that serves public year-in-review links: `wrapped.{baseDomain}/{token}`. It
 * carries no tenant, no share and no caller. Mirrors the API's `SubdomainParser.WrappedHostLabel`.
 *
 * Pure string predicates with no server-only dependencies, so the client and the universal
 * `reroute` hook import them too.
 */
import { isShareHost } from "#lib/share-host.js";

export const WRAPPED_HOST_LABEL = "wrapped";

/** The API prefix the web app forwards from the wrapped host; nothing else reaches the API from it. */
export const WRAPPED_PUBLIC_API_PREFIX = "/api/v4/public/wrapped/";

/** The route a token's path is rerouted to. It answers only on the wrapped host. */
export const WRAPPED_LINK_ROUTE = "/wrapped-link";

/** The route group of every route the wrapped host serves, as SvelteKit names it in a route id. */
export const WRAPPED_PUBLIC_ROUTE_GROUP = "/(wrapped-public)/";

/** 16 lowercase Crockford base32 characters, the API's `ShareTokenGenerator` alphabet. */
const TOKEN = /^[0-9a-hjkmnp-tv-z]{16}$/;

/** The images of a link by file name, with the format the API serves each as. */
export const WRAPPED_IMAGES = { "card.png": "card", "preview.png": "preview" } as const;
export type WrappedImageFile = keyof typeof WRAPPED_IMAGES;

export function isWrappedToken(value: string): boolean {
  return TOKEN.test(value);
}

export function isWrappedImageFile(value: string): value is WrappedImageFile {
  return Object.hasOwn(WRAPPED_IMAGES, value);
}

const hostname = (host: string) => host.split(":")[0]!.toLowerCase();

/**
 * True when the host is exactly `wrapped.{baseDomain}`, ports ignored. Compared whole rather than
 * by a leading label, because a self-hosted base domain may itself start with `wrapped.`.
 */
export function isWrappedHost(host: string | null | undefined, baseDomain: string | null | undefined): boolean {
  if (!host || !baseDomain) return false;
  const base = hostname(baseDomain);
  return base !== "" && hostname(host) === `${WRAPPED_HOST_LABEL}.${base}`;
}

/** A host whose pages are credential-free for everyone: a share link or a public year in review. */
export function isAnonymousHost(host: string | null | undefined, baseDomain: string | null | undefined): boolean {
  return isShareHost(host) || isWrappedHost(host, baseDomain);
}

/**
 * The route path for a public link's path, or undefined when the path is not one: `/{token}` and
 * `/{token}/card.png` map under {@link WRAPPED_LINK_ROUTE}. The match is by shape alone, since
 * `reroute` cannot see the forwarded host; the server hook answers the route on no other host.
 */
export function wrappedLinkPath(pathname: string): string | undefined {
  const parts = pathname.split("/");
  if (parts[0] !== "") return undefined;
  const [, token, file, ...rest] = parts;
  if (!token || !isWrappedToken(token) || rest.length > 0) return undefined;
  if (file === undefined || file === "") return `${WRAPPED_LINK_ROUTE}/${token}`;
  return isWrappedImageFile(file) ? `${WRAPPED_LINK_ROUTE}/${token}/${file}` : undefined;
}
