import { getApiBaseUrl } from "#lib/server/api-client-factory.js";
import { clientAddressHeaders } from "#lib/server/client-address.js";
import { getOriginalHost, getOriginalProto } from "#lib/server/request-host.js";
import { WRAPPED_IMAGES, WRAPPED_PUBLIC_API_PREFIX } from "#lib/wrapped-host.js";
import type { RequestHandler } from "./$types";

/** The API's headers a public image keeps on its way to the browser and the edge cache. */
const PASSED_HEADERS = ["content-type", "etag", "cache-control", "x-robots-tag", "last-modified"];

/**
 * A link's image, streamed from the API with its caching headers. It sends the API no cookie and no
 * credential, only the wrapped host and the client's signed address for the rate limit.
 */
export const GET: RequestHandler = async (event) => {
  const { token, image } = event.params;
  const apiBaseUrl = getApiBaseUrl();
  if (!apiBaseUrl) return new Response(null, { status: 404 });

  const headers = new Headers({
    "X-Forwarded-Proto": getOriginalProto(event.request),
    ...clientAddressHeaders(event),
  });
  const host = getOriginalHost(event.request);
  if (host) headers.set("X-Forwarded-Host", host);
  const ifNoneMatch = event.request.headers.get("if-none-match");
  if (ifNoneMatch) headers.set("If-None-Match", ifNoneMatch);

  const url = new URL(
    `${WRAPPED_PUBLIC_API_PREFIX}${token}/images/${WRAPPED_IMAGES[image]}`,
    apiBaseUrl
  );
  let upstream: Response;
  try {
    upstream = await fetch(url, { headers, redirect: "manual", signal: event.request.signal });
  } catch (cause) {
    if (
      cause instanceof TypeError ||
      (cause instanceof DOMException && cause.name === "AbortError")
    ) {
      return new Response(null, { status: 502 });
    }
    throw cause;
  }
  if (upstream.status !== 200 && upstream.status !== 304) {
    await upstream.body?.cancel();
    return new Response(null, { status: 404 });
  }

  const out = new Headers();
  for (const name of PASSED_HEADERS) {
    const value = upstream.headers.get(name);
    if (value) out.set(name, value);
  }
  return new Response(upstream.status === 304 ? null : upstream.body, {
    status: upstream.status,
    headers: out,
  });
};
