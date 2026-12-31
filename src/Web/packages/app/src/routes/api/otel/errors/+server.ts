import { json } from "@sveltejs/kit";
import type { RequestHandler } from "./$types";
import { trace, SpanStatusCode } from "@opentelemetry/api";
import { randomUUID } from "crypto";
import { redactCapabilityText, redactShareHosts } from "#lib/server/telemetry-redaction.js";

const tracer = trace.getTracer("nocturne-web-client", "1.0.0");

const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const MAX_FIELD_LENGTH = 4096;
const MAX_BODY_BYTES = 16_384;
const MAX_ROUTE_LENGTH = 256;
const ROUTE_ID = /^\/[\w()[\]=.\-/]*$/;

/**
 * Clamps a reported field to a fixed length before it reaches a span attribute. Non-string input
 * reads as absent: the body is caller-supplied JSON, so a number or object here would otherwise
 * throw inside the handler and turn an anonymous report into a 500 plus a logged stack.
 */
const clampField = (value: unknown): string =>
  typeof value === "string" ? value.slice(0, MAX_FIELD_LENGTH) : "";

/**
 * A reported text without the credential of any address in it: the URL of a script in a stack trace
 * has the token of a share host in it. Redacted before the clamp, which could cut a host in two.
 */
const redactedField = (value: unknown): string =>
  typeof value === "string" ? clampField(redactCapabilityText(value)) : "";

/**
 * A SvelteKit route id, which names a page without any value in it, else empty. The report's own
 * `url` is never read: the caller supplies it and it can hold a clock face id, a guest code or a
 * token, so a client that still sends one is ignored rather than redacted.
 */
function routeId(value: unknown): string {
  const route = clampField(value);
  return ROUTE_ID.test(route) ? route.slice(0, MAX_ROUTE_LENGTH) : "";
}

/** The browser's `report-uri` body: one object under `csp-report`. */
type CspViolationBody = Record<string, unknown>;

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);

const SAME_ORIGIN = "self";

/**
 * Reduces a blocked URI to what cannot carry a credential. A public share's token is the first
 * label of its host and a guest link's code is in its path, so a URI on the reporting document's
 * own origin reads as `self`, and any other keeps its origin, less the token of a share host.
 * Keywords such as `inline` and `eval` pass through; anything else unparseable is dropped. The
 * document's own URI is never recorded, for the same reason.
 */
function safeUri(value: unknown, documentOrigin: string | null): string {
  const raw = clampField(value);
  if (/^[a-z-]+:?$/i.test(raw)) return raw;
  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    return "";
  }
  if (!["http:", "https:", "ws:", "wss:"].includes(url.protocol)) return url.protocol;
  if (url.origin === documentOrigin) return SAME_ORIGIN;
  return redactShareHosts(url.origin);
}

/** The first path segment of every page. Any other could be text that a person typed. */
const PAGE_AREAS = new Set([
  "alerts",
  "auth",
  "calendar",
  "clock",
  "community",
  "connect",
  "food",
  "goals",
  "guest",
  "join",
  "meals",
  "notes",
  "notifications",
  "oauth",
  "people",
  "privacy",
  "reports",
  "settings",
  "setup",
  "share",
  "sites",
  "start",
  "teams",
  "tenant",
  "tenants",
  "terms",
  "time-spans",
  "tools",
  "trackers",
  "wrapped",
]);

/** The area of the app the page belongs to: `reports`, `home` for the first page, or `other`. */
function pageArea(documentUri: unknown): string {
  let segment: string;
  try {
    segment = new URL(clampField(documentUri)).pathname.split("/")[1];
  } catch {
    return "";
  }
  if (segment === "") return "home";
  return PAGE_AREAS.has(segment) ? segment : "other";
}

const EXTENSION_SCHEME = /^(?:[a-z-]*-extension|webkit-masked-url):?$/i;

/**
 * Whose script broke the policy: the app's own origin (`self`), a browser extension or another
 * site. Empty when the browser names no source. A browser can name the page itself (`self`) for an
 * inline script that an extension added.
 */
function sourceKind(value: unknown, documentOrigin: string | null): string {
  const source = safeUri(value, documentOrigin);
  if (source === "" || source === SAME_ORIGIN) return source;
  return EXTENSION_SCHEME.test(source) ? "extension" : "other";
}

function originOf(value: unknown): string | null {
  try {
    return new URL(clampField(value)).origin;
  } catch {
    return null;
  }
}

function recordCspViolation(violation: CspViolationBody): void {
  const effectiveDirective = clampField(violation["effective-directive"]);
  const documentOrigin = originOf(violation["document-uri"]);
  const span = tracer.startSpan("csp-violation", {
    attributes: {
      "csp.blocked_uri": safeUri(violation["blocked-uri"], documentOrigin),
      "csp.violated_directive": clampField(violation["violated-directive"]),
      "csp.effective_directive": effectiveDirective,
      "csp.page_area": pageArea(violation["document-uri"]),
      "csp.source_kind": sourceKind(violation["source-file"], documentOrigin),
    },
  });
  span.end();
}

/**
 * Reads the request body with a hard byte ceiling, returning null once the ceiling is passed.
 * Enforcing the limit on bytes actually read means a chunked request (no Content-Length) or a
 * request that understates its length cannot exceed the cap.
 */
async function readBounded(request: Request, maxBytes: number): Promise<string | null> {
  // No body stream at all reads as empty, which the JSON parse below rejects.
  const reader = request.body?.getReader();
  if (!reader) return "";

  const chunks: Uint8Array[] = [];
  let total = 0;

  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      return null;
    }
    chunks.push(value);
  }

  const buffer = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    buffer.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return new TextDecoder().decode(buffer);
}

// Anonymous by design: browser error reports arrive before (or instead of) any
// session, so this endpoint cannot require the instance key. Volume is bounded
// per request by MAX_BODY_BYTES and by the fixed span-attribute clamps.
export const POST: RequestHandler = async ({ request }) => {
  // Content-Length is deliberately not consulted. readBounded enforces the cap on
  // bytes actually read, so a declared length adds no protection, and requiring one
  // would reject any report whose body a hop re-framed as chunked — silently, since
  // the reporter in hooks.client.ts swallows failures.
  const raw = await readBounded(request, MAX_BODY_BYTES);
  if (raw === null) {
    return new Response(null, { status: 413 });
  }

  let body: {
    message: string;
    stack?: string;
    route?: string;
    errorId: string;
    userAgent?: string;
  };

  try {
    body = JSON.parse(raw);
  } catch {
    return json({ error: "Invalid JSON" }, { status: 400 });
  }

  if (typeof body !== "object" || body === null) {
    return json({ error: "Invalid JSON" }, { status: 400 });
  }

  if ("csp-report" in body) {
    const violation: unknown = body["csp-report"];
    if (isRecord(violation)) recordCspViolation(violation);
    return new Response(null, { status: 204 });
  }

  const errorId = UUID_RE.test(body.errorId) ? body.errorId : randomUUID();
  const message = redactedField(body.message);

  const span = tracer.startSpan("client-error", {
    attributes: {
      "error.id": errorId,
      "error.message": message,
      "error.stack": redactedField(body.stack),
      "error.route": routeId(body.route),
      "http.user_agent": clampField(
        body.userAgent ?? request.headers.get("user-agent") ?? undefined
      ),
    },
  });

  span.setStatus({ code: SpanStatusCode.ERROR, message });
  span.end();

  return new Response(null, { status: 204 });
};
