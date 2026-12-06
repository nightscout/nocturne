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

const id = { placeholder: "{id}" };
const token = { placeholder: "{token}" };

/**
 * A credential in the position of a literal sibling route, which the API
 * defines beside it.
 */
const credentialExcept = (placeholder: string, ...literals: string[]) => ({
  placeholder,
  holds: (value: string) => !literals.includes(value.toLowerCase()),
});

/**
 * Every route whose path holds a credential, as the segments it starts with,
 * first match wins: the web app's pages, and the API routes the web server
 * calls or proxies that the API marks with `CredentialRouteValue`. A page path
 * is matched by the token's shape in either case, since the API reads a token
 * in either case; every segment after the API's public prefix is a token,
 * whatever its shape.
 */
const CAPABILITY_ROUTES: readonly (readonly RouteSegment[])[] = [
  ["clock", "config", id],
  ["clock", credentialExcept("{id}", "config")],
  ["guest", { placeholder: "{code}" }],
  [wrappedLinkSegment, token],
  [...wrappedApiSegments, token],
  [
    "api",
    "v4",
    "clockfaces",
    credentialExcept("{id}", "starter", "parts", "preview"),
  ],
  [
    "api",
    "v4",
    "member-invites",
    credentialExcept("{token}", "members", "team-access", "team-staff-blocks"),
  ],
  ["api", "v4", "me", "teams", "invites", token],
  ["api", "v4", "me", "teams", "staff-invites", token],
  ["api", "v4", "me", "teams", "access-links", token],
  ["api", "v4", "tenant-invites", token],
  ["api", "v4", "alert-invites", token],
  ["api", "v4", "chat-identity", "links", "pending", token],
  ["api", "v2", "authorization", "request", { placeholder: "{accessToken}" }],
  [
    {
      placeholder: "{token}",
      holds: (value) => isWrappedToken(value.toLowerCase()),
    },
  ],
];

/**
 * The lowercase names of the query parameters that are a credential; a value
 * becomes the name in braces.
 */
const CREDENTIAL_QUERY_PARAMETERS = new Set([
  "token",
  "code",
  "user_code",
  "claim",
  "state",
]);

/**
 * A query parameter holding the address of a page to return to, which can
 * itself hold a capability link: its value is decoded, redacted as a target and
 * written back encoded.
 */
const RETURN_ADDRESS_PARAMETERS = new Map<string, string>(
  ["returnUrl", "redirect", "next"].map((name): [string, string] => [
    name.toLowerCase(),
    name,
  ])
);

const REMOTE_FUNCTION_PREFIX = "/_app/remote/";
const REMOTE_PAYLOAD_PARAMETER = "payload";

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

/**
 * A remote function's argument travels in the `payload` parameter of its own
 * path, opaque to a reader of the trace and able to hold a capability, so it is
 * always replaced.
 */
function redactCapabilityQuery(
  query: string,
  path: string
): string | undefined {
  const remote = path.startsWith(REMOTE_FUNCTION_PREFIX);
  let changed = false;
  const pairs = query.split("&").map((pair) => {
    const equals = pair.indexOf("=");
    if (equals < 0 || equals === pair.length - 1) return pair;
    let name: string;
    try {
      name = decodeURIComponent(
        pair.slice(0, equals).replaceAll("+", " ")
      ).toLowerCase();
    } catch {
      return pair;
    }
    const key = pair.slice(0, equals);
    const value = pair.slice(equals + 1);
    if (
      CREDENTIAL_QUERY_PARAMETERS.has(name) ||
      (remote && name === REMOTE_PAYLOAD_PARAMETER)
    ) {
      changed = true;
      return `${key}={${name}}`;
    }
    const returnAddress = RETURN_ADDRESS_PARAMETERS.get(name);
    if (returnAddress === undefined) return pair;
    let address: string;
    try {
      address = decodeURIComponent(value.replaceAll("+", " "));
    } catch {
      changed = true;
      return `${key}={${returnAddress}}`;
    }
    const redacted = redactCapabilityTarget(address);
    if (redacted === undefined) return pair;
    changed = true;
    return `${key}=${encodeURIComponent(redacted)}`;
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
    query < 0
      ? undefined
      : redactCapabilityQuery(target.slice(query + 1), path);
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
 * on `host`, in both the old and the stable conventions (`url.query` without
 * its `?`, as the instrumentation sets it); empty when the target holds no
 * credential. They are applied when the span starts, so the token is never set
 * on it.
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
    ...(query < 0 ? {} : { "url.query": redacted.slice(query + 1) }),
  };
}

/**
 * The attributes that replace the URL attributes of a client span for an
 * outgoing request to `path` at `origin` (undici's `fetch`, or Node's http
 * client), in both conventions (`url.query` with its `?`, as undici sets it);
 * empty when the path holds no credential.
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
    ...(query < 0 ? {} : { "url.query": redacted.slice(query) }),
  };
}

/**
 * The options of `getNodeAutoInstrumentations` that redact every capability
 * link (a path credential, a credential query value) from the http and undici
 * instrumentations' spans, as they start.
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
