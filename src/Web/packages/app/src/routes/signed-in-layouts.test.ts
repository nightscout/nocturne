import { describe, it, expect } from "vitest";
import { load as communityLoad } from "./(authenticated)/community/+layout.server";
import { load as notificationsLoad } from "./(authenticated)/notifications/+layout.server";
import { load as oauthLoad } from "./(authenticated)/oauth/+layout.server";
import { load as settingsLoad } from "./(authenticated)/settings/+layout.server";
import { load as toolsLoad } from "./(authenticated)/tools/+layout.server";
import { load as trackersLoad } from "./(authenticated)/trackers/+layout.server";
import { load as guidedSetupLoad } from "./(unauthenticated)/setup/(guided)/+layout.server";
import { signInAddressForRequest } from "#lib/server/request-sign-in.js";

type GuardedLoad = (event: never) => unknown;

const GUARDED: [string, GuardedLoad, string][] = [
  ["community", communityLoad, "/community/translations?locale=fr"],
  ["notifications", notificationsLoad, "/notifications?filter=unread"],
  ["oauth", oauthLoad, "/oauth/consent?client_id=app&scope=glucose.read"],
  ["settings", settingsLoad, "/settings/account?tab=passkeys"],
  ["tools", toolsLoad, "/tools/packing"],
  ["trackers", trackersLoad, "/trackers/sites?view=body"],
  ["guided setup", guidedSetupLoad, "/setup/connectors?step=2"],
];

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
      signInAddressForRequest({ url, request, isRemoteRequest: false }),
  };
  return { url, request, locals } as never;
}

async function outcomeOf(load: GuardedLoad, event: never): Promise<unknown> {
  try {
    await load(event);
  } catch (thrown) {
    return thrown;
  }
  throw new Error("the layout let a signed-out visitor in");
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
});
