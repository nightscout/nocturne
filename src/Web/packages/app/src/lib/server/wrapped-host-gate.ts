import { WRAPPED_PUBLIC_API_PREFIX, WRAPPED_PUBLIC_ROUTE_GROUP } from "#lib/wrapped-host.js";

const REMOTE_CALL_PREFIX = "/_app/remote/";
const READ_METHODS = new Set(["GET", "HEAD"]);

export interface WrappedGateRequest {
  isWrappedHost: boolean;
  /**
   * The path the client asked for, from `request.url`. Not `event.url`: on a remote call SvelteKit
   * sets that, and the matched route, from the client's own `x-sveltekit-pathname` header.
   */
  requestPathname: string;
  /** The matched route's id, after `reroute`; null when no route matched. */
  routeId: string | null;
  /** `event.isRemoteRequest`: a query, command or form call, whatever path it names. */
  isRemoteRequest: boolean;
  method: string;
}

/**
 * Whether a request may go on, or gets an empty 404. The wrapped host serves its own routes, the
 * app's build assets and reads of the public API prefix, and nothing else: no app page, no remote
 * function and no other API path. Its routes and the public prefix answer on no other host.
 *
 * The route id is trusted only for a request that is not a remote call, since a remote call's route
 * is the one its header names. The public player calls no remote function.
 */
export function wrappedHostAllows({
  isWrappedHost,
  requestPathname,
  routeId,
  isRemoteRequest,
  method,
}: WrappedGateRequest): boolean {
  const ownRoute = routeId?.startsWith(WRAPPED_PUBLIC_ROUTE_GROUP) ?? false;
  const publicApi = requestPathname.startsWith(WRAPPED_PUBLIC_API_PREFIX);
  if (!isWrappedHost) return !ownRoute && !publicApi;

  if (isRemoteRequest || requestPathname.startsWith(REMOTE_CALL_PREFIX)) return false;
  if (publicApi) return READ_METHODS.has(method);
  if (ownRoute) return true;
  return requestPathname.startsWith("/_app/");
}
