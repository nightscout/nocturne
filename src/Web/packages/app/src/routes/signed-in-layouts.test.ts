import { describe, it, expect, vi } from "vitest";
import { load as communityLoad } from "./(authenticated)/community/+layout.server";
import { load as notificationsLoad } from "./(authenticated)/notifications/+layout.server";
import { load as oauthLoad } from "./(authenticated)/oauth/+layout.server";
import { load as settingsLoad } from "./(authenticated)/settings/+layout.server";
import { load as sitesLoad } from "./(authenticated)/sites/+layout.server";
import { load as toolsLoad } from "./(authenticated)/tools/+layout.server";
import { load as trackersLoad } from "./(authenticated)/trackers/+layout.server";
import { load as guidedSetupLoad } from "./(unauthenticated)/setup/(guided)/+layout.server";
import { signInAddressForRequest } from "#lib/server/request-sign-in.js";
import { guestLocals } from "#lib/test-utils/guest-locals.js";

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  INSTANCE_KEY: "an-instance-signing-secret",
}));

type GuardedLoad = (event: never) => unknown;

const GUARDED: [string, GuardedLoad, string][] = [
  ["community", communityLoad, "/community/translations?locale=fr"],
  ["notifications", notificationsLoad, "/notifications?filter=unread"],
  ["oauth", oauthLoad, "/oauth/consent?client_id=app&scope=glucose.read"],
  ["settings", settingsLoad, "/settings/account?tab=passkeys"],
  ["sites", sitesLoad, "/sites?kind=sensor"],
  ["tools", toolsLoad, "/tools/packing"],
  ["trackers", trackersLoad, "/trackers/sites?view=body"],
  ["guided setup", guidedSetupLoad, "/setup/connectors?step=2"],
];

/** The sections a guest grant can cover, with the scopes that cover them. */
const GUEST_OPENABLE: [string, GuardedLoad, string, string[]][] = [
  ["tools", toolsLoad, "/tools/packing", ["reports.read", "devices.read"]],
  ["trackers", trackersLoad, "/trackers/sites?view=body", ["alerts.read"]],
];

const GUEST_GRANT_SCOPES = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "alerts.read",
  "reports.read",
];

const GUEST_REFUSED = { status: 403, body: { code: "guest_link_forbidden" } };

/** A live guest page request, with the locals the hooks leave on it for a grant of `permissions`. */
async function guestVisit(page: string, permissions: string[]) {
  const url = new URL(`https://rhys.nocturne.test${page}`);
  const request = new Request(url, { headers: { "x-forwarded-host": url.host } });
  const locals = {
    ...(await guestLocals(permissions)),
    signInAddress: () =>
      signInAddressForRequest({ url, request, isRemoteRequest: false, isDataRequest: false }),
  };
  return { url, request, locals } as never;
}

/** A signed-out page request, with the locals the hooks leave on it. */
function signedOutVisit(page: string, guestLinkExpired = false) {
  const url = new URL(`https://rhys.nocturne.test${page}`);
  const request = new Request(url, {
    headers: { "x-forwarded-host": url.host },
  });
  const locals = {
    isAuthenticated: false,
    user: null,
    guestLinkExpired,
    signInAddress: () =>
      signInAddressForRequest({ url, request, isRemoteRequest: false, isDataRequest: false }),
  };
  return { url, request, locals } as never;
}

async function outcomeOf(load: GuardedLoad, event: never): Promise<unknown> {
  try {
    await load(event);
  } catch (thrown) {
    return thrown;
  }
  throw new Error("the layout let the request in");
}

describe("a layout only a signed-in person may open", () => {
  it.each(GUARDED)(
    "sends a signed-out visitor to %s to sign in, returning to the page",
    async (_name, load, page) => {
      expect(await outcomeOf(load, signedOutVisit(page))).toMatchObject({
        status: 303,
        location: `/auth/login?returnUrl=${encodeURIComponent(page)}`,
      });
    }
  );

  it.each(GUARDED)(
    "tells a browser whose guest link has ended that it expired, on %s",
    async (_name, load, page) => {
      expect(await outcomeOf(load, signedOutVisit(page, true))).toMatchObject({
        status: 401,
        body: { code: "guest_link_expired" },
      });
    }
  );

  it.each(GUARDED)(
    "refuses a live guest on %s whose grant holds only glucose, never sending it to sign in",
    async (_name, load, page) => {
      expect(await outcomeOf(load, await guestVisit(page, ["glucose.read"]))).toMatchObject(
        GUEST_REFUSED
      );
    }
  );

  it.each(GUARDED.filter(([name]) => !GUEST_OPENABLE.some(([open]) => open === name)))(
    "refuses every live guest on %s, whatever its grant holds",
    async (_name, load, page) => {
      expect(await outcomeOf(load, await guestVisit(page, GUEST_GRANT_SCOPES))).toMatchObject(
        GUEST_REFUSED
      );
    }
  );

  it.each(GUEST_OPENABLE)(
    "opens %s to a live guest whose grant covers it",
    async (_name, load, page, scopes) => {
      await expect(Promise.resolve(load(await guestVisit(page, scopes)))).resolves.not.toThrow();
    }
  );

  it.each(GUEST_OPENABLE.filter(([, , , scopes]) => scopes.length > 1))(
    "refuses a live guest on %s whose grant covers only part of it",
    async (_name, load, page, scopes) => {
      expect(await outcomeOf(load, await guestVisit(page, scopes.slice(1)))).toMatchObject(
        GUEST_REFUSED
      );
    }
  );
});
