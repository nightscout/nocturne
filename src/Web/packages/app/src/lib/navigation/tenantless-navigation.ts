/**
 * Navigation filtering for tenantless hosts (the apex and reserved dashboard slugs).
 *
 * Almost every page in the app reads or writes one tenant's data, and on a tenantless host there is
 * no tenant for the API to resolve — those pages would render a shell and then 404. The tenantless
 * surface is therefore whatever the API admits without a tenant.
 */

import { tenantlessSettingsHrefs } from "#lib/navigation/settings-navigation.svelte.js";

/** The hrefs that are meaningful without a resolved tenant. */
function tenantlessHrefs(): Set<string> {
  return new Set([
    "/", // the cross-tenant overview
    "/settings",
    ...tenantlessSettingsHrefs(),
  ]);
}

/**
 * Routes the whole-path list cannot name: a team's pages, the old address of a team's page, and the
 * pages a team's manager link, staff link and access link open.
 */
const TENANTLESS_ROUTE_PATTERNS: readonly RegExp[] = [
  /^\/settings\/teams\/[^/]+$/,
  /^\/people\/rules$/,
  /^\/people\/teams\/[^/]+$/,
  /^\/people\/teams\/[^/]+\/(people|groups)$/,
  /^\/people\/teams\/[^/]+\/groups\/[^/]+$/,
  /^\/teams\/join$/,
  /^\/teams\/join-staff$/,
  /^\/teams\/access$/,
];

interface NavLike {
  href?: string;
  children?: NavLike[];
}

/**
 * Keep only the navigation reachable on a tenantless host. A parent whose children are all
 * tenant-scoped is dropped along with them, so no empty group is left behind.
 */
export function filterTenantlessNav<T extends NavLike>(items: readonly T[]): T[] {
  const allowed = tenantlessHrefs();

  return items
    .map((item) => {
      if (!item.children) return item;
      const children = item.children.filter((c) => c.href && allowed.has(c.href));
      return { ...item, children };
    })
    .filter((item) =>
      item.children ? item.children.length > 0 : !!item.href && allowed.has(item.href)
    );
}

/** Whether a pathname is reachable on a tenantless host. */
export function isTenantlessRoute(pathname: string): boolean {
  return (
    tenantlessHrefs().has(pathname) ||
    TENANTLESS_ROUTE_PATTERNS.some((pattern) => pattern.test(pathname))
  );
}
