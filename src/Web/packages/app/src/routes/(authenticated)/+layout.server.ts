import { redirect } from "@sveltejs/kit";
import type { LayoutServerLoad } from "./$types";
import { checkOnboarding } from "#lib/server/onboarding-check.js";
import { startPageOpening } from "#lib/server/page-opening.js";
import { readReportTimeZone } from "#lib/server/patient-timezone.js";
import { getRequestStatus } from "#lib/server/request-status.js";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import { SHARE_UNAVAILABLE_PATH } from "#lib/share-host.js";
import { toIsoString } from "#lib/utils/api-date.js";
import type { RelayAlertStatusResponse, RelayNoticeResponse } from "#lib/api/index.js";
import { toTenantSwitcherTargets, type TenantSwitcherTarget } from "#lib/utils/tenant-host.js";
import { autoLoginEndpoint, autoLoginRedirect } from "#lib/server/auto-login.js";
import { refuseExpiredGuestLink } from "#lib/navigation/guest-link-expired.js";
import { PILL_ROWS_COOKIE, parsePillRows } from "#lib/components/status-pills/pill-rows.js";
import { SIDEBAR_COOKIE_NAME } from "#lib/components/ui/sidebar/constants.js";

/** Permissions that grant read access to glucose data (mirrors API's CanRead + OAuth scopes). */
const GLUCOSE_READ_PERMISSIONS = [
  "*",
  "api:*",
  "api:*:read",
  "readable",
  "glucose.read",
  "glucose.readwrite",
  "health.read",
  "health.readwrite",
];

function hasGlucoseReadPermission(permissions: string[]): boolean {
  return permissions.some((p) => GLUCOSE_READ_PERMISSIONS.includes(p));
}

/** A failed read hides the banner: it is a nudge, and must not take the shell down with it. */
async function readShowBackupSignInPrompt(apiClient: App.Locals["apiClient"]): Promise<boolean> {
  try {
    return (await apiClient.backupSignInPrompt.getBackupSignInPrompt()).show ?? false;
  } catch (error) {
    console.error("Failed to read the backup sign-in prompt:", error);
    return false;
  }
}

/** A failed read hides the relay-down banner, for the same reason. */
async function readRelayAlertStatus(
  apiClient: App.Locals["apiClient"]
): Promise<RelayAlertStatusResponse> {
  try {
    return await apiClient.relayAlertStatus.getRelayAlertStatus();
  } catch (error) {
    console.error("Failed to read the relay alert status:", error);
    return { show: false };
  }
}

/** A failed read hides the relay banner, for the same reason. */
async function readRelayNotice(apiClient: App.Locals["apiClient"]): Promise<RelayNoticeResponse> {
  try {
    return await apiClient.relayNotice.getRelayNotice();
  } catch (error) {
    console.error("Failed to read the relay notice:", error);
    return { show: false };
  }
}

/** A failed read hides the reminder, for the same reason. */
async function readRecoveryEmailPrompt(
  apiClient: App.Locals["apiClient"]
): Promise<{ show: boolean; hasAddress: boolean }> {
  try {
    const prompt = await apiClient.recoveryEmailPrompt.getRecoveryEmailPrompt();
    return { show: prompt.show ?? false, hasAddress: prompt.hasAddress ?? false };
  } catch (error) {
    console.error("Failed to read the recovery email prompt:", error);
    return { show: false, hasAddress: false };
  }
}

/** A failed read hides the switcher: it is navigation, and must not take the shell down with it. */
async function readTenantTargets(
  apiClient: App.Locals["apiClient"]
): Promise<TenantSwitcherTarget[]> {
  try {
    return toTenantSwitcherTargets(await apiClient.myTenants.getMyTenants(true));
  } catch (error) {
    console.error("Failed to read the tenant switcher targets:", error);
    return [];
  }
}

export const load: LayoutServerLoad = async ({
  locals,
  cookies,
  url,
  untrack,
  parent,
  depends,
  route,
  params,
  isDataRequest,
}) => {
  depends(SHELL_DATA_KEY);

  // Untracked, so SvelteKit reuses this load's data across client navigations instead of re-running
  // it whenever the path changes: the URL only shapes a cookie flag and the login return address.
  const { protocol, pathname, search, origin } = untrack(() => ({
    protocol: url.protocol,
    pathname: url.pathname,
    search: url.search,
    origin: url.origin,
  }));

  const { routeId, routeParams, searchParams } = untrack(() => ({
    routeId: route.id,
    routeParams: { date: "date" in params ? params.date : undefined },
    searchParams: new URLSearchParams(url.search),
  }));
  const opening = startPageOpening(locals, routeId, searchParams, isDataRequest, routeParams);

  // Resolved by the root layout from the request host and the API's answer for the apex. Read
  // first because it qualifies the setup redirect below.
  const { tenantless } = await parent();

  // Tenant status drives the anonymous-access gate and the demo banner. Shared with the root
  // layout's tenantless check, and null on failure — default to no anonymous access then
  // (fail safe: require sign-in rather than over-expose).
  // Started with the status call so the prompt read adds no round-trip of its own; it never
  // rejects, so a redirect below leaves nothing unhandled.
  const backupSignInPrompt =
    locals.user && !locals.isGuestSession
      ? readShowBackupSignInPrompt(locals.apiClient)
      : Promise.resolve(false);
  const relayNotice: Promise<RelayNoticeResponse> =
    locals.user && !locals.isGuestSession
      ? readRelayNotice(locals.apiClient)
      : Promise.resolve({ show: false });
  const relayAlertStatus: Promise<RelayAlertStatusResponse> =
    locals.user && !locals.isGuestSession
      ? readRelayAlertStatus(locals.apiClient)
      : Promise.resolve({ show: false });
  const recoveryEmailPrompt =
    locals.user && !locals.isGuestSession
      ? readRecoveryEmailPrompt(locals.apiClient)
      : Promise.resolve({ show: false, hasAddress: false });
  const tenantTargets =
    locals.user && !locals.isGuestSession
      ? readTenantTargets(locals.apiClient)
      : Promise.resolve([]);
  // Never on a tenantless host: no patient is behind it.
  const reportTimeZone = tenantless ? Promise.resolve(null) : readReportTimeZone(locals);
  const status = await getRequestStatus(locals);
  const anonymousReadAccess = status?.anonymousReadAccess ?? false;

  // Public read is served only on the share host ({token}.share.{baseDomain}); the bare tenant
  // host stays login-only even when the tenant has sharing enabled. The API enforces this too
  // (it grants public read only under ShareAccess); this gate just avoids rendering the shell and
  // then bursting 401s on the bare host.
  // Security headers for the share host (Referrer-Policy, X-Robots-Tag) are applied for every
  // response in hooks.server.ts (securityHeadersHandle).
  const publicViewAllowed = locals.isShareHost && anonymousReadAccess;

  // Resolved above every redirect below, because none of them reaches anywhere a share host can
  // act on: /auth/login wants a session this host holds none of by construction, and /setup offers
  // a first-run wizard on an instance a share link only resolves on once it is past setup — which
  // reads as "this deployment is broken" to whoever was handed the link. A share host that grants
  // nothing has a link that was rotated, disabled, or never valid; it is also what a status call
  // that simply failed looks like from here, so the page it lands on claims neither.
  if (locals.isShareHost && !publicViewAllowed) {
    throw redirect(303, SHARE_UNAVAILABLE_PATH);
  }

  // Guest sessions bypass onboarding — the data owner's instance is already set up.
  let onboardingComplete = false;
  if (!locals.isGuestSession && !publicViewAllowed) {
    // If the instance needs setup, redirect there regardless of auth state.
    // This covers fresh installs where no tenant or credentials exist yet.
    const onboarding = await checkOnboarding(cookies, locals.apiClient, protocol === "https:");
    if (!onboarding.isComplete) {
      throw redirect(303, "/setup");
    }
    onboardingComplete = true;
  }

  // A fresh instance with no resolved tenant reports "setup_required" — send it to setup rather
  // than bouncing an anonymous visitor to login.
  //
  // Not on a tenantless host. So does every apex of a multi-tenant install and every reserved
  // dashboard slug, because the status endpoint reports "setup_required" for any request that
  // resolves no tenant, whatever the reason. Redirecting those would put the fresh-install wizard
  // in front of a production deployment that already has tenants, and the dashboard would never
  // render at all. A genuinely fresh install is caught above instead: checkOnboarding reads the
  // 503 the API serves when no tenant exists.
  if (!tenantless && !publicViewAllowed && status?.status === "setup_required") {
    throw redirect(303, "/setup");
  }

  // Redirect anonymous visitors to login unless they are on the share host of a tenant with
  // sharing enabled. The share host keeps serving its read-only dashboard, so the shell is never
  // rendered for a visitor who would otherwise see a burst of 401s and a client bounce.
  //
  // Where auto-login applies (a demo tenant, or dev auto-login) the visitor goes straight to its
  // endpoint: the status in hand already decides it, and the login page would only fetch it again
  // to redirect onward, costing every first visit a round-trip. A demo visitor reaches this when
  // no session was minted in hooks (mintDemoSession). A browser whose guest link has ended is
  // refused here, ahead of the guards of the layouts below, which apply the same rule.
  if (!locals.isAuthenticated || !locals.user) {
    if (!publicViewAllowed) {
      if (locals.guestLinkExpired) refuseExpiredGuestLink();
      const returnUrl = pathname + search;
      const endpoint = autoLoginEndpoint(status, locals.isShareHost);
      throw redirect(
        303,
        (endpoint && autoLoginRedirect(endpoint, returnUrl, origin)) ?? locals.signInAddress()
      );
    }
  }

  // Enable realtime glucose data for:
  // - Authenticated users with a glucose read permission
  // - Anonymous visitors on the share host of a tenant that grants public read access
  // The API enforces authorization on each endpoint as defense in depth.
  //
  // Never on a tenantless host: there is no tenant whose glucose could be read, and the
  // permissions reported there are the raw JWT scopes rather than tenant-derived ones — so a
  // platform admin carrying "*" would otherwise open a websocket that reconnects forever and
  // burst a day of entries, devicestatus, profile and tracker reads against 404s.
  const canViewRealtimeData = tenantless
    ? false
    : locals.isAuthenticated
      ? hasGlucoseReadPermission(locals.effectivePermissions ?? [])
      : publicViewAllowed;
  locals.prefetchInitialReads = canViewRealtimeData;

  const isDemo = status?.isDemo ?? false;
  const nextResetAt = toIsoString(status?.nextResetAt);
  const nextVisitorResetAt = toIsoString(status?.nextVisitorResetAt);

  const showBackupSignInPrompt = !tenantless && !isDemo && (await backupSignInPrompt);
  const resolvedTenantTargets = await tenantTargets;
  // One banner at a time: the backup sign-in prompt is the more urgent, so the reminder waits for it.
  const recoveryEmail = await recoveryEmailPrompt;
  const showRecoveryEmailPrompt =
    !tenantless && !isDemo && !showBackupSignInPrompt && recoveryEmail.show;

  return {
    opening: await opening,
    reportTimeZone: await reportTimeZone,
    user: locals.user ?? null,
    isGuestSession: locals.isGuestSession ?? false,
    guestExpiresAt: locals.guestExpiresAt ?? null,
    canViewRealtimeData,
    showBackupSignInPrompt,
    showRecoveryEmailPrompt,
    recoveryEmailHasAddress: recoveryEmail.hasAddress,
    relayNotice: !tenantless && !isDemo ? await relayNotice : { show: false },
    relayAlertStatus: !tenantless && !isDemo ? await relayAlertStatus : { show: false },
    tenantTargets: resolvedTenantTargets,
    isDemo,
    nextResetAt,
    nextVisitorResetAt,
    demoKind: status?.demoKind ?? null,
    onboardingComplete,
    pillRows: parsePillRows(cookies.get(PILL_ROWS_COOKIE)),
    // The sidebar records its own open state in this cookie; reading it back here is what makes a
    // collapsed sidebar stay collapsed across reloads instead of opening on every page load.
    sidebarOpen: cookies.get(SIDEBAR_COOKIE_NAME) !== "false",
  };
};
