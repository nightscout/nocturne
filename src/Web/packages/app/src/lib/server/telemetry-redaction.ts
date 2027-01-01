/**
 * Keeps every capability link out of the web server's traces, as the API's `CredentialPathRedactor`
 * keeps its credentials out of the API's. A clock face id, a guest code, a year-in-review token and
 * an invite or sign-in token are each the whole credential: anyone who reads one from the collector
 * can open the link. A credential's path segment becomes its placeholder (`{id}`, `{code}`,
 * `{token}`), the value of a credential query parameter becomes the parameter's own placeholder,
 * and the token of a public share, the first label of its host, becomes `{token}`.
 *
 * The API holds the list of routes and parameters, for its own telemetry too, and the API build
 * writes it to `credential-routes`.
 */
import {
  CREDENTIAL_QUERY_PARAMETERS,
  CREDENTIAL_ROUTES,
  RETURN_ADDRESS_PARAMETERS,
} from "@nocturne/api-client/credential-routes";
import { isWrappedToken } from "#lib/wrapped-host.js";

/**
 * A segment the route matches by name or by pattern, any other value, or a credential that `holds`
 * accepts.
 */
type RouteSegment =
  | { literal: string }
  | { pattern: RegExp }
  | { any: true }
  | { placeholder: string; holds: (value: string) => boolean };

function routeSegments(path: string, except: readonly string[]): RouteSegment[] {
  const others = new Set(except.map((literal) => literal.toLowerCase()));
  const segments = path.split("/").filter(Boolean);
  return segments.map((segment, i) => {
    if (segment === "*") return { any: true };
    if (!segment.startsWith("{")) return { literal: segment.toLowerCase() };
    const last = i === segments.length - 1;
    return { placeholder: segment, holds: (value) => !last || !others.has(value.toLowerCase()) };
  });
}

const token: RouteSegment = { placeholder: "{token}", holds: () => true };

/** The `bot<id>:<token>` segment every Telegram address starts with. */
const telegramBot: RouteSegment = {
  placeholder: "{token}",
  holds: (value) => /^bot\d+(:|%3a)/i.test(value),
};
const discordVersion: RouteSegment = { pattern: /^v\d+$/i };
const discordId: RouteSegment = { pattern: /^\d+$/ };
const slackHook: RouteSegment = { pattern: /^(actions|app|commands|services)$/i };
const slackTeam: RouteSegment = { pattern: /^[TE][A-Z0-9]+$/ };

/**
 * Every route whose path holds a credential, as the segments it starts with, first match wins.
 * After the API's comes the wrapped host's `/{token}`, which `reroute` maps to a page: only its
 * shape tells it from a page of the app, and it is matched in either case, since the API reads a
 * token in either case. Last come the addresses of the chat platforms the bot calls.
 */
const CAPABILITY_ROUTES: readonly (readonly RouteSegment[])[] = [
  ...CREDENTIAL_ROUTES.map(({ path, except }) => routeSegments(path, except)),
  [{ placeholder: "{token}", holds: (value) => isWrappedToken(value.toLowerCase()) }],
  [telegramBot],
  [{ literal: "file" }, telegramBot],
  [{ literal: "api" }, discordVersion, { literal: "webhooks" }, discordId, token],
  [{ literal: "api" }, { literal: "webhooks" }, discordId, token],
  [{ literal: "api" }, discordVersion, { literal: "interactions" }, discordId, token],
  [slackHook, slackTeam, { pattern: /^\w+$/ }, token],
];

const byLowerCaseName = (names: readonly string[]) =>
  new Map(names.map((name): [string, string] => [name.toLowerCase(), name]));

const credentialParameters = byLowerCaseName(CREDENTIAL_QUERY_PARAMETERS);
const returnAddressParameters = byLowerCaseName(RETURN_ADDRESS_PARAMETERS);

/**
 * How deep return addresses are followed into each other. A deeper one is replaced whole: each
 * level encodes the ones inside it again, so an unlimited depth lets one long query cost seconds.
 */
const MAX_ADDRESS_DEPTH = 4;

const REMOTE_FUNCTION_PREFIX = "/_app/remote/";
const REMOTE_PAYLOAD_PARAMETER = "payload";

/** `value` decoded, or as written when an escape in it is malformed. */
function decoded(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

/**
 * `text` with the token of every public share host in it replaced; `text` itself when it holds
 * none. A match starts only where a label does, after an escape such as `%2F` too, so a long text
 * costs one pass.
 */
export function redactShareHosts(text: string): string {
  return text.replace(/(?:(?<![\w%-])|(?<=%[0-9a-f]{2}))[\w-]+(?=\.share\.)/gi, "{token}");
}

/**
 * `pathname` with its credential segment replaced, or undefined when it holds none. Empty segments
 * count for nothing, as the server's own routing drops them, and are kept as written; an escaped
 * route name is the name, as routing reads it.
 */
export function redactCapabilityPath(pathname: string): string | undefined {
  const parts = pathname.split("/");
  const segments = parts.filter((part) => part !== "").map(decoded);
  const route = CAPABILITY_ROUTES.find(
    (candidate) =>
      segments.length >= candidate.length &&
      candidate.every((expected, i) => {
        const segment = segments[i]!;
        if ("literal" in expected) return segment.toLowerCase() === expected.literal;
        if ("pattern" in expected) return expected.pattern.test(segment);
        return "any" in expected || expected.holds(segment);
      })
  );
  if (route === undefined) return undefined;

  let index = 0;
  return parts
    .map((part) => {
      if (part === "") return part;
      const expected = route[index++];
      return expected !== undefined && "placeholder" in expected ? expected.placeholder : part;
    })
    .join("/");
}

/**
 * A remote function's argument travels in the `payload` parameter of its own path, opaque to a
 * reader of the trace and able to hold a capability, so it is always replaced.
 */
function redactCapabilityQuery(query: string, path: string, depth: number): string | undefined {
  const remote = decoded(path).startsWith(REMOTE_FUNCTION_PREFIX);
  let changed = false;
  const pairs = query.split("&").map((pair) => {
    const equals = pair.indexOf("=");
    if (equals < 0 || equals === pair.length - 1) return pair;
    const name = decoded(pair.slice(0, equals).replaceAll("+", " ")).toLowerCase();
    const key = pair.slice(0, equals);
    const value = pair.slice(equals + 1);
    const credential =
      credentialParameters.get(name) ??
      (remote && name === REMOTE_PAYLOAD_PARAMETER ? name : undefined);
    if (credential !== undefined) {
      changed = true;
      return `${key}={${credential}}`;
    }
    const returnAddress = returnAddressParameters.get(name);
    if (returnAddress === undefined) return pair;
    if (depth === MAX_ADDRESS_DEPTH) {
      changed = true;
      return `${key}={${returnAddress}}`;
    }
    let address: string;
    try {
      address = decodeURIComponent(value.replaceAll("+", " "));
    } catch {
      changed = true;
      return `${key}={${returnAddress}}`;
    }
    const redacted = redactAddress(address, depth + 1);
    if (redacted === undefined) return pair;
    changed = true;
    return `${key}=${encodeURIComponent(redacted)}`;
  });
  return changed ? pairs.join("&") : undefined;
}

/**
 * A path with an optional query (`/abc?x=1`), redacted as {@link redactCapabilityPath}; undefined
 * when it holds no credential.
 */
export function redactCapabilityTarget(target: string): string | undefined {
  return redactTarget(target, 0);
}

function redactTarget(target: string, depth: number): string | undefined {
  const query = target.indexOf("?");
  const path = query < 0 ? target : target.slice(0, query);
  const redactedPath = redactCapabilityPath(path);
  const redactedQuery =
    query < 0 ? undefined : redactCapabilityQuery(target.slice(query + 1), path, depth);
  if (redactedPath === undefined && redactedQuery === undefined) return undefined;
  return (redactedPath ?? path) + (query < 0 ? "" : `?${redactedQuery ?? target.slice(query + 1)}`);
}

/** A path or an absolute URL with its credentials replaced, or undefined when it holds none. */
function redactAddress(address: string, depth: number): string | undefined {
  const origin = /^[a-z][a-z0-9+.-]*:\/\/[^/?#]*/i.exec(address)?.[0] ?? "";
  const rest = address.slice(origin.length);
  const redacted = redactShareHosts(origin + (redactTarget(rest, depth) ?? rest));
  return redacted === address ? undefined : redacted;
}

/**
 * A message or a stack trace with the credentials of every address in it replaced. A frame's line
 * and column stay.
 */
export function redactCapabilityText(text: string): string {
  const redacted = text.replace(/(?:(?:http|https|ws|wss):\/|)\/[^\s"'`<>()]+/gi, (match) => {
    const position = /:\d+$|:\d+:\d+$/.exec(match)?.[0] ?? "";
    const address = match.slice(0, match.length - position.length);
    return (redactAddress(address, 0) ?? address) + position;
  });
  return redactShareHosts(redacted);
}

/**
 * An absolute URL, its host and target redacted; undefined when it holds no credential or does not
 * parse. The fragment is left out.
 */
export function redactCapabilityUrl(href: string): string | undefined {
  let url: URL;
  try {
    url = new URL(href);
  } catch {
    return undefined;
  }
  return redactAddress(`${url.origin}${url.pathname}${url.search}`, 0);
}

type HeaderValue = string | string[] | undefined;

/**
 * The attributes of a redacted `target`; `queryPrefix` is what the instrumentation sets before a
 * query.
 */
function targetAttributes(target: string, queryPrefix: "" | "?"): Record<string, string> {
  const query = target.indexOf("?");
  return {
    "http.target": target,
    "url.path": query < 0 ? target : target.slice(0, query),
    ...(query < 0 ? {} : { "url.query": queryPrefix + target.slice(query + 1) }),
  };
}

/**
 * The attributes that replace the URL and host attributes of the http instrumentation's span for an
 * incoming request to `target` (the request line's path and query), in both the old and the stable
 * conventions (`url.query` without its `?`, as the instrumentation sets it); empty when neither the
 * target nor a host holds a credential. They are applied when the span starts, so the token is
 * never set on it. The instrumentation takes `server.address` from one of three headers, so a share
 * host in any of them replaces it.
 */
export function incomingSpanAttributes(
  target: string | undefined,
  headers: Record<string, HeaderValue>
): Record<string, string> {
  const redacted = target === undefined ? undefined : redactCapabilityTarget(target);
  const shareHost = [headers.forwarded, headers["x-forwarded-host"], headers.host]
    .flat()
    .map((value) => /\{token\}\.share\.[\w.-]+/i.exec(redactShareHosts(value ?? ""))?.[0])
    .find((redactedHost) => redactedHost !== undefined);
  const host = [headers.host].flat()[0] ?? "localhost";
  return {
    ...(redacted === undefined
      ? {}
      : {
          ...targetAttributes(redacted, ""),
          "http.url": `http://${redactShareHosts(host)}${redacted}`,
        }),
    ...(shareHost === undefined ? {} : { "server.address": shareHost }),
  };
}

/**
 * The attributes that replace the URL and host attributes of a client span for an outgoing request
 * to `path` at `origin` (undici's `fetch`, or Node's http client), in both conventions (`url.query`
 * with its `?`, as undici sets it); empty when neither holds a credential.
 */
export function clientSpanAttributes(
  origin: string,
  path: string | undefined
): Record<string, string> {
  const redactedOrigin = redactShareHosts(origin).replace(/\/+$/, "");
  const isShare = redactShareHosts(origin) !== origin;
  const redacted = path === undefined ? undefined : redactCapabilityTarget(path);
  if (redacted === undefined && !isShare) return {};
  const target = redacted ?? path ?? "/";
  return {
    ...targetAttributes(target, "?"),
    "url.full": `${redactedOrigin}${target}`,
    "http.url": `${redactedOrigin}${target}`,
    ...(isShare
      ? { "server.address": redactedOrigin.replace(/^.*\/\//, "").replace(/:\d+$/, "") }
      : {}),
  };
}

/**
 * The options of `getNodeAutoInstrumentations` that redact every capability link (a path
 * credential, a credential query value, the host of a public share) from the http and undici
 * instrumentations' spans, as they start.
 */
export const capabilityRedactingInstrumentations = {
  "@opentelemetry/instrumentation-http": {
    startIncomingSpanHook: (request: { url?: string; headers: Record<string, HeaderValue> }) =>
      incomingSpanAttributes(request.url, request.headers),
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
