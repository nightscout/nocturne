/**
 * Helpers for recovering the original client-facing host and protocol from a request behind the
 * YARP gateway, and for resolving the effective tenant host.
 *
 * Shared by hooks.server.ts (proxying / session validation) and any server route that needs to talk
 * to the backend API with correct tenant resolution (e.g. the realtime handshake-ticket endpoint).
 */

// Imported from the shared (non-server) module, and re-exported below, so the client 401
// interceptor and these server hooks share one definition of the share-host shape.
import { isShareHost } from "#lib/share-host.js";
import { isAnonymousHost } from "#lib/wrapped-host.js";

/**
 * Get the original client-facing host from the request. YARP suppresses the original Host header
 * when transforms are configured, replacing it with the internal destination host. The original
 * host is preserved in X-Forwarded-Host, which we must read first.
 */
export function getOriginalHost(request: Request): string | null {
  return request.headers.get("x-forwarded-host") ?? request.headers.get("host");
}

/**
 * Get the original client-facing protocol from the request. When behind a TLS-terminating reverse
 * proxy (YARP), the internal request is plain HTTP but X-Forwarded-Proto carries the original
 * scheme. We must forward this to internal API calls so the API's HTTPS enforcement middleware
 * treats them as secure.
 */
export function getOriginalProto(request: Request): string {
  return (
    request.headers.get("x-forwarded-proto") ?? (request.url.startsWith("https") ? "https" : "http")
  );
}

/**
 * Extract the tenant slug from a request host, mirroring the API's SubdomainParser: strip the base
 * domain suffix, whatever its label count. `nocturne.example.com` is as valid a base domain as
 * `example.com`, so the number of labels carries no meaning — only the suffix does.
 *
 * Returns null on the apex, on an unrelated host, or when BASE_DOMAIN is unset. Ports are ignored
 * on both sides, and the slug keeps the host's own casing because tenant slugs are looked up
 * case-sensitively.
 *
 * A share host ({token}.share.{baseDomain}) yields "{token}.share" rather than a tenant, so callers
 * that can be reached on one must filter it with isShareHost.
 */
export function extractTenantSlug(
  host: string | null | undefined,
  baseDomain: string | null | undefined
): string | null {
  if (!host || !baseDomain) return null;

  const hostname = host.split(":")[0]!;
  const baseHostname = baseDomain.split(":")[0]!;
  if (!baseHostname) return null;

  const suffix = `.${baseHostname}`;
  if (!hostname.toLowerCase().endsWith(suffix.toLowerCase())) return null;

  return hostname.slice(0, -suffix.length) || null;
}

/**
 * Cookie set during setup to carry the tenant slug while the user is still on the apex domain.
 * httpOnly, 1-hour TTL, cleaned up by markSetupComplete. See setupSlugToPrepend.
 */
export const SETUP_TENANT_COOKIE = "nocturne-setup-tenant";

/**
 * The setup tenant slug the request's host may need in front of it, or null when the setup cookie
 * asks for nothing on this host. When it names one, the host's own status decides (withSetupSlug).
 *
 * Never on a share host: the cookie is a leftover of whoever last ran setup in this browser, and
 * prepending a slug to {token}.share.{baseDomain} yields a host the API resolves no share from, so
 * a stale cookie would decide whether the shared view renders or the visitor is bounced to sign-in.
 * The wrapped host is passed on unchanged for the same reason: the API serves public links only on
 * that exact host.
 */
export function setupSlugToPrepend(
  host: string | null,
  cookies: { get(name: string): string | undefined }
): string | null {
  if (!host || isAnonymousHost(host, process.env.BASE_DOMAIN)) return null;
  const slug = cookies.get(SETUP_TENANT_COOKIE);
  return slug && !host.startsWith(`${slug}.`) ? slug : null;
}

/**
 * The host API calls name during setup. `hostTenantSlug` is the tenant the API resolves on `host`
 * itself (its status's `tenantSlug`), or null when that is none or unknown.
 *
 * The apex of a single-site install already resolves its one site, and may serve no subdomain, so
 * it stays the apex: the addresses the API hands out from it (uploader setup, services) must open.
 * Anywhere else the slug goes in front, so the apex of a multi-site install resolves the new
 * tenant.
 */
export function withSetupSlug(
  host: string,
  setupSlug: string,
  hostTenantSlug: string | null | undefined
): string {
  return hostTenantSlug === setupSlug ? host : `${setupSlug}.${host}`;
}

/** The host API calls for this request name, resolved once per request by the hooks. */
export function getEffectiveHost(locals: Pick<App.Locals, "effectiveHost">): string | null {
  return locals.effectiveHost;
}

export { isShareHost };
