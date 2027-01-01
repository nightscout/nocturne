/**
 * What a page reads and writes: the signed-in person's own data, one site's (a tenant's), or the
 * whole server's. A tenantless host (the apex, or a reserved dashboard slug) serves every page but
 * the site ones, so each endpoint a person or server page calls has to be admitted in
 * TenantResolutionMiddleware.TenantlessAllowedPaths, and the page never falls back on the open
 * site.
 */
export type PageScope = "person" | "site" | "server";

/** Whether a page of this scope is served by a tenantless host. A page with none is a site's. */
export function servedWithoutSite(scope: PageScope | undefined): boolean {
  return scope === "person" || scope === "server";
}
