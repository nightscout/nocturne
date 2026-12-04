/**
 * Keeps the token of a public year-in-review link out of the web server's traces, as the API's
 * `CredentialPathRedactor` keeps it out of the API's: the token's segment becomes `{token}` in the
 * page paths (`/{token}`, `/{token}/card.png`, `/wrapped-link/{token}`) and in the API's public
 * prefix (`/api/v4/public/wrapped/{token}/...`). The token is the whole credential: anyone who reads
 * it from the collector can open the link.
 */
import { WRAPPED_LINK_ROUTE, WRAPPED_PUBLIC_API_PREFIX, isWrappedToken } from "#lib/wrapped-host.js";

export const TOKEN_PLACEHOLDER = "{token}";

/**
 * `pathname` with its token segment replaced, or undefined when it holds none. A page path is matched
 * by the token's shape in either case, since the API reads a token in either case; every segment after
 * the API's public prefix is a token, whatever its shape.
 */
export function redactWrappedPath(pathname: string): string | undefined {
  if (pathname.startsWith(WRAPPED_PUBLIC_API_PREFIX)) {
    const rest = pathname.slice(WRAPPED_PUBLIC_API_PREFIX.length);
    const slash = rest.indexOf("/");
    if (slash === 0 || rest === "") return undefined;
    return WRAPPED_PUBLIC_API_PREFIX + TOKEN_PLACEHOLDER + (slash < 0 ? "" : rest.slice(slash));
  }

  const prefix = pathname.startsWith(`${WRAPPED_LINK_ROUTE}/`) ? WRAPPED_LINK_ROUTE : "";
  const parts = pathname.slice(prefix.length).split("/");
  const token = parts[1];
  if (parts[0] !== "" || !token || !isWrappedToken(token.toLowerCase())) return undefined;
  return prefix + ["", TOKEN_PLACEHOLDER, ...parts.slice(2)].join("/");
}

/** A path with an optional query (`/abc?x=1`), redacted as {@link redactWrappedPath}; undefined when it holds no token. */
export function redactWrappedTarget(target: string): string | undefined {
  const query = target.indexOf("?");
  const path = query < 0 ? target : target.slice(0, query);
  const redacted = redactWrappedPath(path);
  return redacted === undefined ? undefined : redacted + (query < 0 ? "" : target.slice(query));
}

/** An absolute URL, redacted as {@link redactWrappedPath}; undefined when it holds no token or does not parse. */
export function redactWrappedUrl(href: string): string | undefined {
  let url: URL;
  try {
    url = new URL(href);
  } catch {
    return undefined;
  }
  const redacted = redactWrappedPath(url.pathname);
  return redacted === undefined ? undefined : `${url.origin}${redacted}${url.search}`;
}

/**
 * The attributes that replace the URL attributes of the http instrumentation's span for an incoming
 * request to `target` (the request line's path and query) on `host`, in both the old and the stable
 * conventions; empty when the target holds no token. They are applied when the span starts, so the
 * token is never set on it.
 */
export function incomingSpanAttributes(target: string | undefined, host: string | undefined): Record<string, string> {
  const redacted = target === undefined ? undefined : redactWrappedTarget(target);
  if (redacted === undefined) return {};
  const query = redacted.indexOf("?");
  return {
    "http.target": redacted,
    "http.url": `http://${host ?? "localhost"}${redacted}`,
    "url.path": query < 0 ? redacted : redacted.slice(0, query),
  };
}

/**
 * The attributes that replace the URL attributes of a client span for an outgoing request to `path`
 * at `origin` (undici's `fetch`, or Node's http client), in both conventions; empty when the path
 * holds no token.
 */
export function clientSpanAttributes(origin: string, path: string | undefined): Record<string, string> {
  const redacted = path === undefined ? undefined : redactWrappedTarget(path);
  if (redacted === undefined) return {};
  const query = redacted.indexOf("?");
  const full = `${origin.replace(/\/+$/, "")}${redacted}`;
  return {
    "url.full": full,
    "url.path": query < 0 ? redacted : redacted.slice(0, query),
    "http.url": full,
    "http.target": redacted,
  };
}

/**
 * The options of `getNodeAutoInstrumentations` that redact the token from the http and undici
 * instrumentations' spans, as they start.
 */
export const tokenRedactingInstrumentations = {
  "@opentelemetry/instrumentation-http": {
    startIncomingSpanHook: (request: { url?: string; headers: { host?: string } }) =>
      incomingSpanAttributes(request.url, request.headers.host),
    startOutgoingSpanHook: (options: {
      protocol?: string | null;
      host?: string | null;
      hostname?: string | null;
      path?: string | null;
    }) =>
      clientSpanAttributes(
        `${options.protocol ?? "http:"}//${options.host ?? options.hostname ?? "localhost"}`,
        options.path ?? undefined,
      ),
  },
  "@opentelemetry/instrumentation-undici": {
    startSpanHook: (request: { origin: string; path: string }) => clientSpanAttributes(request.origin, request.path),
  },
};
