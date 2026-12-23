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

/**
 * The host name in what the reader typed or pasted: an address copied from the browser loses its
 * scheme, path, query and trailing dot. A port stays, so `isDomain` refuses it.
 *
 * Where every site is a subdomain of one `baseDomain`, a single label is the site's name, so
 * `rhys` reads as `rhys.{baseDomain}`.
 */
export function normaliseSite(value: string, baseDomain?: string): string {
    const host = value
        .trim()
        .replace(/^[a-z][a-z0-9+.-]*:\/\//i, "")
        .split(/[/?#]/, 1)[0]
        .replace(/\.$/, "")
        .toLowerCase();
    return baseDomain && isLabel(host) ? `${host}.${baseDomain}` : host;
}

/** How a link into the reader's site is shown, reported as `utm_medium`. */
export type SiteLinkMedium = "link" | "button" | "markdown";

/**
 * The page under `root` that a link sits on, reported as `utm_content`. `root` is the resolved
 * path of the docs, which carries the site's base path.
 */
export function pageSlug(pathname: string, root: string): string {
    const path = pathname.startsWith(root) ? pathname.slice(root.length) : pathname;
    const slug = path.split("/").filter(Boolean).join("/");
    return slug === "" ? "overview" : slug;
}

/**
 * An address on the reader's site, tagged so the site's analytics can tell which docs page sent
 * the reader there.
 */
export function siteUrl(host: string, path: string, medium: SiteLinkMedium, content: string): string {
    const url = new URL(path.startsWith("/") ? path : `/${path}`, `https://${host}`);
    url.searchParams.set("utm_source", "docs");
    url.searchParams.set("utm_medium", medium);
    url.searchParams.set("utm_content", content);
    return url.href;
}
