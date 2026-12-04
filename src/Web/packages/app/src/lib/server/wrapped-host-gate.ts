import { WRAPPED_PUBLIC_API_PREFIX, WRAPPED_PUBLIC_ROUTE_GROUP } from "#lib/wrapped-host.js";

const REMOTE_CALL_PREFIX = "/_app/remote/";
const READ_METHODS = new Set(["GET", "HEAD"]);

export interface WrappedGateRequest {
  isWrappedHost: boolean;
  pathname: string;
  /** The matched route's id, after `reroute`; null when no route matched. */
  routeId: string | null;
  method: string;
}

/**
 * Whether a request may go on, or gets an empty 404. The wrapped host serves its own routes, the
 * app's build assets and reads of the public API prefix, and nothing else: no app page, no remote
 * function and no other API path. Its routes and the public prefix answer on no other host.
 */
export function wrappedHostAllows({ isWrappedHost, pathname, routeId, method }: WrappedGateRequest): boolean {
  const ownRoute = routeId?.startsWith(WRAPPED_PUBLIC_ROUTE_GROUP) ?? false;
  const publicApi = pathname.startsWith(WRAPPED_PUBLIC_API_PREFIX);
  if (!isWrappedHost) return !ownRoute && !publicApi;

  if (publicApi) return READ_METHODS.has(method);
  if (ownRoute) return true;
  return pathname.startsWith("/_app/") && !pathname.startsWith(REMOTE_CALL_PREFIX);
}
