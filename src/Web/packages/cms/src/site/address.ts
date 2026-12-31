// @wc-ignore
const LABEL_CHARS = /^[a-z0-9-]+$/i;

function isLabel(label: string): boolean {
  return (
    label.length >= 1 &&
    label.length <= 63 &&
    LABEL_CHARS.test(label) &&
    !label.startsWith("-") &&
    !label.endsWith("-")
  );
}

/** A host name of at least two labels, with no scheme, port or path, and not an IP address. */
export function isDomain(value: string): boolean {
  const labels = value.split(".");
  return (
    value.length <= 253 &&
    labels.length >= 2 &&
    labels.every(isLabel) &&
    /^[a-z]/i.test(labels[labels.length - 1])
  );
}

/** A {@link isDomain} with or without a port. */
export function isSiteAddress(value: string): boolean {
  const [host, port, ...rest] = value.split(":");
  return (
    rest.length === 0 &&
    isDomain(host) &&
    (port === undefined || (/^[1-9][0-9]{0,4}$/.test(port) && Number(port) <= 65535))
  );
}

export type SiteRefusal = "ip" | "http" | "port";

/**
 * Why Nocturne cannot be at what the reader gave, when there is more to say than that it is not a
 * domain. A passkey belongs to a domain name, and only a page on https can use one. An http address
 * without a port is the https one on almost every server, but the port of an http address never
 * speaks https.
 */
export function siteRefusal(value: string): SiteRefusal | undefined {
  const domain = normaliseSite(value);
  const parts = domain.split(":");
  const labels = parts[0].split(".");
  // Two colons are an IPv6 address, which has no name in front of them.
  const isV4 = labels.length === 4 && labels.every((label) => /^\d+$/.test(label));
  if (isV4 || (parts.length > 2 && /^\[?[0-9a-f]*$/.test(parts[0]))) return "ip";
  if (isDomain(parts[0]) && parts.length > 1 && !isSiteAddress(domain)) return "port";
  return /^\s*http:/i.test(value) && domain.includes(":") ? "http" : undefined;
}

/**
 * The host name in what the reader typed or pasted: an address copied from the browser loses its
 * scheme, path, query and trailing dot. A port stays, unless it is the one of the scheme.
 *
 * Where every site is a subdomain of one `baseDomain`, a single label is the site's name, so `rhys`
 * reads as `rhys.{baseDomain}`.
 */
export function normaliseSite(value: string, baseDomain?: string): string {
  const host = value
    .trim()
    .replace(/^[a-z][a-z0-9+.-]*:\/\//i, "")
    .split(/[/?#]/, 1)[0]
    .replace(/^\s*http:/i.test(value) ? /:80$/ : /:443$/, "")
    .replace(/\.(?=:\d*$|$)/, "")
    .toLowerCase();
  return baseDomain && isLabel(host) ? `${host}.${baseDomain}` : host;
}

/** How a link into the reader's site is shown, reported as `utm_medium`. */
export type SiteLinkMedium = "link" | "button" | "markdown";

/**
 * The page under `root` that a link sits on, reported as `utm_content`. `root` is the resolved path
 * of the docs, which carries the site's base path.
 */
export function pageSlug(pathname: string, root: string): string {
  const path = pathname.startsWith(root) ? pathname.slice(root.length) : pathname;
  const slug = path.split("/").filter(Boolean).join("/");
  return slug === "" ? "overview" : slug;
}

/**
 * An address on the reader's site, tagged so the site's analytics can tell which docs page sent the
 * reader there.
 */
export function siteUrl(
  host: string,
  path: string,
  medium: SiteLinkMedium,
  content: string
): string {
  const url = new URL(path.startsWith("/") ? path : `/${path}`, `https://${host}`);
  url.searchParams.set("utm_source", "docs");
  url.searchParams.set("utm_medium", medium);
  url.searchParams.set("utm_content", content);
  return url.href;
}
