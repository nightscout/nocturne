import type { LayoutServerLoad } from "./$types";
import { PUBLIC_DEFAULT_LANGUAGE } from "$app/env/public";
import type { Cookies } from "@sveltejs/kit";
import type {
  DataSourceLabel,
  PendingIdentityLinkDto,
  RegionEnergyUnit,
  UserDisplayPreferences,
} from "#lib/api/index.js";
import { resolvePermissions } from "#lib/server/resolve-permissions.js";
import {
  displayPreferenceLayers,
  displayPreferenceSources,
} from "#lib/server/display-preference-layers.js";
import { classifyRequestHost, isTenantlessHost } from "#lib/server/tenantless-host.js";
import { getOriginalProto } from "#lib/server/request-host.js";
import { getRequestStatus } from "#lib/server/request-status.js";
import { isFrameableByAnySite } from "#lib/server/security-headers.js";
import { AUTH_COOKIE_NAMES, readPendingIdentityLink } from "#lib/config/auth-cookies.js";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import { parseLastSignIn } from "#lib/components/auth/last-sign-in.js";
import { LANGUAGE_COOKIE_NAME, resolveLanguage } from "#lib/stores/appearance-store.svelte.js";

/**
 * The owner's presentation settings, for the viewers with no account of their own to save any: a
 * public share and a guest link. They should see the data the way its owner reads it (their units,
 * their clock, their colours) rather than the frontend's defaults. Only presentation crosses; the
 * owner's display language does not, because adopting it would rewrite the viewer's own
 * base-domain-wide language cookie. A refused call leaves the viewer on the defaults instead of
 * failing the page.
 */
async function resolveTenantPresentation(
  locals: App.Locals
): Promise<UserDisplayPreferences | null> {
  if (!locals.isShareHost && !locals.isGuestSession) return null;

  try {
    return await locals.apiClient.tenantAppearance.getTenantAppearance();
  } catch {
    return null;
  }
}

/**
 * How each data source id is named, for every page that shows a source's name. Read here so the
 * names reach the server markup and the first client render, and once per full page load. A viewer
 * with no session who is not on a share (the sign-in pages) and a host with no tenant have no
 * source to name; a refused or failed call leaves the names to the title-case fallback instead of
 * failing the page.
 */
async function resolveDataSourceLabels(
  locals: App.Locals,
  tenantless: boolean
): Promise<DataSourceLabel[]> {
  if (tenantless || (!locals.isAuthenticated && !locals.isShareHost)) return [];

  try {
    return await locals.apiClient.dataSourceLabels.getDataSourceLabels();
  } catch {
    return [];
  }
}

/**
 * The food energy unit of every region format, for whoever can read food: the viewers that
 * {@link resolveDataSourceLabels} serves. A failed call leaves a viewer who follows their region on
 * the frontend's default unit instead of failing the page.
 */
async function resolveRegionEnergyUnits(
  locals: App.Locals,
  tenantless: boolean
): Promise<RegionEnergyUnit[] | null> {
  if (tenantless || (!locals.isAuthenticated && !locals.isShareHost)) return null;

  try {
    const options = await locals.apiClient.metadata.getDisplayPreferenceOptions();
    return options.regionEnergyUnits ?? null;
  } catch {
    return null;
  }
}

/**
 * The identity a provider sign-in offered to an existing account, when this browser holds one: the
 * provider's name for the sign-in page, and the question once its account has signed in. The API
 * decides what this viewer may read of it. A failed call asks nothing now and leaves the offer, and
 * so does a page any site may frame.
 */
async function resolveIdentityOffer(
  locals: App.Locals,
  cookies: Cookies,
  request: Request,
  pathname: string
): Promise<PendingIdentityLinkDto | null> {
  const { isAnonymousHost, isShareHost } = locals;
  if (isAnonymousHost || isFrameableByAnySite({ isShareHost, pathname })) return null;
  if (!readPendingIdentityLink(cookies, getOriginalProto(request))) return null;

  try {
    return (await locals.apiClient.pendingIdentityLink.get()).offer ?? null;
  } catch {
    return null;
  }
}

/**
 * Root layout server load function. Provides session data to all routes. Auth gating is handled by
 * route group layouts. Setup/recovery mode detection is in hooks.server.ts.
 */
export const load: LayoutServerLoad = async ({
  locals,
  request,
  cookies,
  depends,
  url,
  untrack,
}) => {
  depends(SHELL_DATA_KEY);

  // The wrapped host has no tenant, no session and no owner whose presentation to show, so this
  // load asks the API nothing there.
  if (locals.isWrappedHost) return anonymousLayoutData();

  // Tenant identity is resolved here, from the request host against BASE_DOMAIN,
  // so the browser never has to guess it by counting hostname labels. A share
  // host carries a token rather than a slug, so it has no tenant to name, and a
  // reserved dashboard slug names no single tenant either.
  const { kind, slug: tenantSlug, baseDomain, dashboardSlugs } = classifyRequestHost(request);

  // Resolved once here, for every route: the apex needs the API's answer (does a sole tenant
  // resolve behind it?) and asking per-page would repeat both the question and the round-trip.
  // Children read `tenantless` from this layout's data via parent().
  const tenantless = isTenantlessHost(
    kind,
    kind === "apex" ? Boolean((await getRequestStatus(locals))?.tenantSlug) : false
  );

  // Together with the scopes because on a share host both are API round-trips and neither
  // reads the other.
  const [tenantPresentation, permissions, dataSourceLabels, regionEnergyUnits, identityOffer] =
    await Promise.all([
      resolveTenantPresentation(locals),
      resolvePermissions(locals),
      resolveDataSourceLabels(locals, tenantless),
      resolveRegionEnergyUnits(locals, tenantless),
      // Untracked, so that a navigation does not run this whole load again.
      resolveIdentityOffer(
        locals,
        cookies,
        request,
        untrack(() => url.pathname)
      ),
    ]);
  locals.tenantPresentation = tenantPresentation;
  const sources = displayPreferenceSources(locals, cookies, tenantPresentation);
  const displayPreferences = displayPreferenceLayers(sources);
  const displayLanguage = resolveLanguage(
    locals.isAuthenticated ? locals.user?.preferredLanguage : null,
    cookies.get(LANGUAGE_COOKIE_NAME)
  );

  const hasAccount = locals.isAuthenticated && !locals.isGuestSession;

  return {
    displayPreferences,
    displayLanguage,
    serverPreferences: sources.serverPrefs,
    tenantPreferences: sources.tenantPreferences,
    user: locals.user,
    isAuthenticated: locals.isAuthenticated,
    hasAccount,
    isShareHost: locals.isShareHost,
    effectivePermissions: permissions.scopes ?? [],
    limitTo24Hours: permissions.limitTo24Hours ?? false,
    refusedAsDemoSubject: permissions.refusedAsDemoSubject ?? false,
    refusedStaffWritesAsDemoSubject: permissions.refusedStaffWritesAsDemoSubject ?? false,
    demoPersona: permissions.demoPersona ?? null,
    isPlatformAdmin: locals.isPlatformAdmin,
    isPlatformAccessGrant: locals.isPlatformAccessGrant ?? false,
    isHandedOffSession: locals.isHandedOffSession ?? false,
    tenantSlug,
    tenantless,
    dataSourceLabels,
    regionEnergyUnits,
    baseDomain,
    dashboardSlugs,
    // Read here rather than from document.cookie so the login form renders its "Last used" badge
    // in the server markup, and the buttons don't reorder under the visitor on hydration.
    lastSignIn: parseLastSignIn(cookies.get(AUTH_COOKIE_NAMES.lastSignIn)),
    identityOffer,
    isWrappedHost: false,
  };
};

/**
 * The root layout's data with no viewer, tenant or presentation behind it. It reads no cookie: the
 * wrapped host's page is cached publicly, so it is the same for every viewer.
 */
function anonymousLayoutData() {
  return {
    displayPreferences: [],
    displayLanguage: resolveLanguage(PUBLIC_DEFAULT_LANGUAGE),
    serverPreferences: null,
    tenantPreferences: null,
    user: null,
    isAuthenticated: false,
    hasAccount: false,
    isShareHost: false,
    effectivePermissions: [],
    limitTo24Hours: false,
    refusedAsDemoSubject: false,
    refusedStaffWritesAsDemoSubject: false,
    demoPersona: null,
    isPlatformAdmin: false,
    isPlatformAccessGrant: false,
    isHandedOffSession: false,
    tenantSlug: null,
    tenantless: false,
    dataSourceLabels: [],
    regionEnergyUnits: null,
    baseDomain: process.env.BASE_DOMAIN ?? null,
    dashboardSlugs: [],
    lastSignIn: null,
    identityOffer: null,
    isWrappedHost: true,
  };
}
