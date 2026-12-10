import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";
import {
  CLIENT_IP_HEADER,
  CLIENT_IP_SIGNATURE_HEADER,
} from "#lib/server/client-address.js";

const HOP_BY_HOP_HEADERS = [
  "Connection",
  "Keep-Alive",
  "Proxy-Connection",
  "TE",
  "Transfer-Encoding",
  "Upgrade",
];

/** RFC 9110 section 7.6.1. */
function stripHopByHop(headers: Headers): void {
  const named = (headers.get("Connection") ?? "")
    .split(",")
    .map((name) => name.trim())
    .filter((name) => name.length > 0);
  for (const name of [...HOP_BY_HOP_HEADERS, ...named]) {
    headers.delete(name);
  }
}

/** The subset of SvelteKit's Cookies the proxy reads. */
export interface ProxyCookieReader {
  get(name: string): string | undefined;
}

export interface ProxyHeaderInput {
  /** Headers of the incoming browser request, forwarded onward as-is apart from the below. */
  requestHeaders: Headers;
  /** Host the API should resolve the tenant from, or null to leave the header off. */
  effectiveHost: string | null | undefined;
  /** Scheme the browser used, for the API's URL building behind the proxy. */
  proto: string;
  /** Whether this request arrived on a public share host. */
  isShareHost: boolean;
  /** Whether this request arrived on the public year-in-review host. */
  isWrappedHost?: boolean;
  cookies: ProxyCookieReader;
}

/**
 * Headers for one proxied /api request.
 *
 * This proxy carries end-user browser calls, so it forwards only the user's own credentials and
 * never the instance key — attaching that would authenticate anonymous visitors as admin and
 * bypass per-tenant public access. Any client-supplied instance headers are stripped for the
 * same reason.
 *
 * On a share host it forwards no credentials at all (see authHandle). Here the incoming Cookie
 * header has to be deleted rather than merely left unread, since it is passed through onward
 * as-is. The wrapped host also drops Authorization and the legacy api-secret header: the only API
 * it reaches is anonymous.
 */
export function buildProxyHeaders({
  requestHeaders,
  effectiveHost,
  proto,
  isShareHost,
  isWrappedHost = false,
  cookies,
}: ProxyHeaderInput): Headers {
  const headers = new Headers(requestHeaders);

  stripHopByHop(headers);
  // The body is buffered: fetch sets its own length, and an Expect has nothing left to wait for.
  headers.delete("Content-Length");
  headers.delete("Expect");

  if (effectiveHost) {
    headers.set("X-Forwarded-Host", effectiveHost);
  }
  headers.set("X-Forwarded-Proto", proto);

  headers.delete("X-Instance-Key");
  headers.delete("X-Instance-Service");

  // On this path the address the API partitions on is the X-Forwarded-For entry the gateway left,
  // forwarded on with the rest of the incoming headers. A client-written pair is unsigned and so
  // ignored, but it has no business travelling either.
  headers.delete(CLIENT_IP_HEADER);
  headers.delete(CLIENT_IP_SIGNATURE_HEADER);

  if (isWrappedHost) {
    headers.delete("Cookie");
    headers.delete("Authorization");
    headers.delete("api-secret");
    return headers;
  }

  if (isShareHost) {
    headers.delete("Cookie");
    return headers;
  }

  const forwarded = [
    AUTH_COOKIE_NAMES.accessToken,
    AUTH_COOKIE_NAMES.refreshToken,
    AUTH_COOKIE_NAMES.guestSession,
    AUTH_COOKIE_NAMES.platformAccess,
    AUTH_COOKIE_NAMES.recoverySession,
  ]
    .map((name) => {
      const value = cookies.get(name);
      return value ? `${name}=${value}` : null;
    })
    .filter((pair) => pair !== null);

  if (forwarded.length > 0) {
    headers.set("Cookie", forwarded.join("; "));
  }

  return headers;
}

/**
 * Headers for the response the proxy hands back to the browser. fetch has already decoded the
 * body, so the encoding and length the API sent no longer describe it.
 */
export function buildProxyResponseHeaders(upstream: Headers): Headers {
  const headers = new Headers(upstream);
  stripHopByHop(headers);
  headers.delete("Content-Encoding");
  headers.delete("Content-Length");
  return headers;
}
