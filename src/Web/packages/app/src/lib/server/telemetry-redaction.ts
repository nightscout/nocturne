/**
 * Keeps every capability link out of the web server's traces, as the API's
 * `CredentialPathRedactor` keeps its credentials out of the API's. A clock face
 * id, a guest code, a year-in-review token and an invite or sign-in token are
 * each the whole credential: anyone who reads one from the collector can open
 * the link. A credential's path segment becomes its placeholder (`{id}`,
 * `{code}`, `{token}`) and the value of a credential query parameter becomes
 * the parameter's own placeholder.
 */
import {
  WRAPPED_LINK_ROUTE,
  WRAPPED_PUBLIC_API_PREFIX,
  isWrappedToken,
} from "#lib/wrapped-host.js";

/**
 * A segment the route matches by name, or a credential that `holds` accepts and
 * replaces with `placeholder`.
 */
type RouteSegment =
  | string
  | { placeholder: string; holds?: (value: string) => boolean };

const wrappedLinkSegment = WRAPPED_LINK_ROUTE.slice(1);
const wrappedApiSegments = WRAPPED_PUBLIC_API_PREFIX.split("/").filter(Boolean);

/**
 * Every route whose path holds a credential, as the segments it starts with,
 * first match wins. A page path is matched by the token's shape in either case,
 * since the API reads a token in either case; every segment after the API's
 * public prefix is a token, whatever its shape.
 */
const CAPABILITY_ROUTES: readonly (readonly RouteSegment[])[] = [
  ["clock", "config", { placeholder: "{id}" }],
  ["clock", { placeholder: "{id}" }],
  ["guest", { placeholder: "{code}" }],
  [wrappedLinkSegment, { placeholder: "{token}" }],
  [...wrappedApiSegments, { placeholder: "{token}" }],
  ["api", "v4", "clockfaces", { placeholder: "{id}" }],
  [
    {
      placeholder: "{token}",
      holds: (value) => isWrappedToken(value.toLowerCase()),
    },
  ],
];

const CREDENTIAL_QUERY_PARAMETERS = new Set(["token", "code", "user_code"]);

/**
 * `pathname` with its credential segment replaced, or undefined when it holds
 * none. Empty segments count for nothing, as the server's own routing drops
 * them, and are kept as written.
 */
export function redactCapabilityPath(pathname: string): string | undefined {
  const parts = pathname.split("/");
  const segments = parts.filter((part) => part !== "");
  const route = CAPABILITY_ROUTES.find(
    (candidate) =>
      segments.length >= candidate.length &&
      candidate.every((expected, i) => {
        const segment = segments[i]!;
        return typeof expected === "string"
          ? segment.toLowerCase() === expected
          : (expected.holds?.(segment) ?? true);
      })
  );
  if (route === undefined) return undefined;

  let index = 0;
  return parts
    .map((part) => {
      if (part === "") return part;
      const expected = route[index++];
      return typeof expected === "object" ? expected.placeholder : part;
    })
    .join("/");
}

function redactCapabilityQuery(query: string): string | undefined {
  let changed = false;
  const pairs = query.split("&").map((pair) => {
    const equals = pair.indexOf("=");
    if (equals < 0 || equals === pair.length - 1) return pair;
    let name = pair.slice(0, equals);
    try {
      name = decodeURIComponent(name.replaceAll("+", " "));
    } catch {
      return pair;
    }
    name = name.toLowerCase();
    if (!CREDENTIAL_QUERY_PARAMETERS.has(name)) return pair;
    changed = true;
    return `${pair.slice(0, equals)}={${name}}`;
  });
  return changed ? pairs.join("&") : undefined;
}

/**
 * A path with an optional query (`/abc?x=1`), redacted as
 * {@link redactCapabilityPath}; undefined when it holds no credential.
 */
export function redactCapabilityTarget(target: string): string | undefined {
  const query = target.indexOf("?");
  const path = query < 0 ? target : target.slice(0, query);
  const redactedPath = redactCapabilityPath(path);
  const redactedQuery =
    query < 0 ? undefined : redactCapabilityQuery(target.slice(query + 1));
  if (redactedPath === undefined && redactedQuery === undefined)
    return undefined;
  return (
    (redactedPath ?? path) +
    (query < 0 ? "" : `?${redactedQuery ?? target.slice(query + 1)}`)
  );
}

/**
 * An absolute URL, redacted as {@link redactCapabilityTarget}; undefined when it
 * holds no credential or does not parse.
 */
export function redactCapabilityUrl(href: string): string | undefined {
  let url: URL;
  try {
    url = new URL(href);
  } catch {
    return undefined;
  }
  const redacted = redactCapabilityTarget(url.pathname + url.search);
  return redacted === undefined ? undefined : `${url.origin}${redacted}`;
}

/**
 * The attributes that replace the URL attributes of the http instrumentation's
 * span for an incoming request to `target` (the request line's path and query)
 * on `host`, in both the old and the stable conventions; empty when the target
 * holds no credential. They are applied when the span starts, so the token is
 * never set on it.
 */
export function incomingSpanAttributes(
  target: string | undefined,
  host: string | undefined
): Record<string, string> {
  const redacted =
    target === undefined ? undefined : redactCapabilityTarget(target);
  if (redacted === undefined) return {};
  const query = redacted.indexOf("?");
  return {
    "http.target": redacted,
    "http.url": `http://${host ?? "localhost"}${redacted}`,
    "url.path": query < 0 ? redacted : redacted.slice(0, query),
  };
}

/**
 * The attributes that replace the URL attributes of a client span for an
 * outgoing request to `path` at `origin` (undici's `fetch`, or Node's http
 * client), in both conventions; empty when the path holds no credential.
 */
export function clientSpanAttributes(
  origin: string,
  path: string | undefined
): Record<string, string> {
  const redacted =
    path === undefined ? undefined : redactCapabilityTarget(path);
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
 * The options of `getNodeAutoInstrumentations` that redact the token from the
 * http and undici instrumentations' spans, as they start.
 */
export const tokenRedactingInstrumentations = {
  "@opentelemetry/instrumentation-http": {
    startIncomingSpanHook: (request: {
      url?: string;
      headers: { host?: string };
    }) => incomingSpanAttributes(request.url, request.headers.host),
    startOutgoingSpanHook: (options: {
      protocol?: string | null;
      host?: string | null;
      hostname?: string | null;
      path?: string | null;
    }) =>
      clientSpanAttributes(
        `${options.protocol ?? "http:"}//${options.host ?? options.hostname ?? "localhost"}`,
        options.path ?? undefined
      ),
  },
  "@opentelemetry/instrumentation-undici": {
    startSpanHook: (request: { origin: string; path: string }) =>
      clientSpanAttributes(request.origin, request.path),
  },
};
