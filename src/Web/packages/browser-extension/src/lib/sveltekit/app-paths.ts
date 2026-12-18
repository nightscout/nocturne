/**
 * `$app/paths` for the app components the extension renders. A page of the app is a page of the
 * linked server, so `resolve` answers with its absolute URL, which the popup opens in a tab.
 */
let server = "";

/** The linked server's origin, set before any app component renders. */
export function setServer(origin: string): void {
  server = origin.replace(/\/$/, "");
}

/** A route id (leading `/`) loses its groups and has its params filled in; a path is used as is. */
export function resolve(id: string, params?: Record<string, string>): string {
  let path = id.startsWith("/") ? id.replace(/\/\([^/]+\)/g, "") : `/${id}`;
  for (const [key, value] of Object.entries(params ?? {})) {
    path = path.replace(`[${key}]`, encodeURIComponent(value));
  }
  return `${server}${path}`;
}

export function asset(file: string): string {
  return chrome.runtime.getURL(file);
}
