import { describe, it, expect, vi } from "vitest";
import { guestLocals } from "#lib/test-utils/guest-locals.js";
import { SHOWN_ADDRESS_HEADER } from "#lib/navigation/sign-in-address.js";
import { requireSignedIn, signInAddressForRequest } from "./request-sign-in";

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  INSTANCE_KEY: "an-instance-signing-secret",
}));

const ORIGIN = "https://nocturne.test";
const ENDPOINT = `${ORIGIN}/_app/remote/abc123/getThing`;

/** What the browser's query call looks like to the app: the endpoint as `event.url`, no page header. */
function browserQuery(referer?: string, headers: Record<string, string> = {}) {
  return {
    isRemoteRequest: true,
    isDataRequest: false,
    url: new URL(ENDPOINT),
    request: new Request(ENDPOINT, {
      headers: {
        "x-forwarded-host": "nocturne.test",
        ...headers,
        ...(referer === undefined ? {} : { referer }),
      },
    }),
  };
}

const loginFor = (page: string) => `/auth/login?returnUrl=${encodeURIComponent(page)}`;

describe("signInAddressForRequest", () => {
  describe("for a query the browser calls", () => {
    it("returns to the page named by a same-origin Referer, with its query", () => {
      expect(signInAddressForRequest(browserQuery(`${ORIGIN}/people/wall?group=family`))).toBe(
        loginFor("/people/wall?group=family")
      );
    });

    it("drops the Referer's fragment", () => {
      expect(signInAddressForRequest(browserQuery(`${ORIGIN}/reports#tir`))).toBe(
        loginFor("/reports")
      );
    });

    it("never returns to another origin's Referer", () => {
      expect(signInAddressForRequest(browserQuery("https://evil.test/steal"))).toBe("/auth/login");
    });

    it("never returns to a Referer on another port or scheme of this host", () => {
      expect(signInAddressForRequest(browserQuery("http://nocturne.test/reports"))).toBe(
        "/auth/login"
      );
      expect(signInAddressForRequest(browserQuery("https://nocturne.test:8443/reports"))).toBe(
        "/auth/login"
      );
    });

    it("is the bare address when there is no Referer", () => {
      expect(signInAddressForRequest(browserQuery())).toBe("/auth/login");
    });

    it("is the bare address when the Referer is not a URL", () => {
      expect(signInAddressForRequest(browserQuery("not a url"))).toBe("/auth/login");
    });
  });

  describe("behind the edge", () => {
    const internal = "http://web.internal:3000/_app/remote/abc123/getThing";

    function viaEdge(referer: string) {
      return {
        isRemoteRequest: true,
        isDataRequest: false,
        url: new URL(internal),
        request: new Request(internal, {
          headers: {
            referer,
            "x-forwarded-proto": "https",
            "x-forwarded-host": "acme.nocturne.test",
          },
        }),
      };
    }

    it("compares the Referer with the origin the edge reports, not the forwarded address", () => {
      expect(signInAddressForRequest(viaEdge("https://acme.nocturne.test/reports?range=7d"))).toBe(
        loginFor("/reports?range=7d")
      );
    });

    it("refuses a Referer on any other origin", () => {
      expect(signInAddressForRequest(viaEdge("http://web.internal:3000/reports"))).toBe(
        "/auth/login"
      );
      expect(signInAddressForRequest(viaEdge("https://other.nocturne.test/reports"))).toBe(
        "/auth/login"
      );
      expect(signInAddressForRequest(viaEdge("http://acme.nocturne.test/reports"))).toBe(
        "/auth/login"
      );
    });
  });

  describe("for every other request", () => {
    it("returns to the page of event.url", () => {
      const url = new URL(`${ORIGIN}/people/wall?group=family`);
      const request = new Request(url);
      expect(
        signInAddressForRequest({ isRemoteRequest: false, isDataRequest: false, url, request })
      ).toBe(loginFor("/people/wall?group=family"));
    });

    it("returns to the page SvelteKit left on event.url, not the data request's address", () => {
      const request = new Request(
        `${ORIGIN}/reports/__data.json?range=7d&x-sveltekit-invalidated=01`
      );
      const url = new URL(`${ORIGIN}/reports?range=7d`);
      expect(
        signInAddressForRequest({ isRemoteRequest: false, isDataRequest: false, url, request })
      ).toBe(loginFor("/reports?range=7d"));
    });

    describe("when the browser names the address it shows", () => {
      const asked = (shown: string, isDataRequest = true) => {
        const url = new URL(`${ORIGIN}/settings/account?linked=success`);
        const request = new Request(url, { headers: { [SHOWN_ADDRESS_HEADER]: shown } });
        return signInAddressForRequest({ isRemoteRequest: false, isDataRequest, url, request });
      };

      it("returns there", () => {
        expect(asked("/settings/account?tab=security")).toBe(
          loginFor("/settings/account?tab=security")
        );
      });

      it.each(["https://evil.test/", "//evil.test", "/\\\\evil.test", "/a/..//evil.test", ""])(
        "never returns to %j",
        (shown) => {
          expect(asked(shown)).toBe(loginFor("/settings/account?linked=success"));
        }
      );

      it("takes it only from a request for page data", () => {
        expect(asked("/reports", false)).toBe(loginFor("/settings/account?linked=success"));
      });
    });

    it("ignores a Referer from another origin", () => {
      const url = new URL(`${ORIGIN}/reports`);
      const request = new Request(url, { headers: { referer: "https://evil.test/steal" } });
      expect(
        signInAddressForRequest({ isRemoteRequest: false, isDataRequest: false, url, request })
      ).toBe(loginFor("/reports"));
    });

    it("returns to the page a command or form names in x-sveltekit-pathname", () => {
      const request = new Request(ENDPOINT, {
        method: "POST",
        headers: { "x-sveltekit-pathname": "/settings", "x-sveltekit-search": "?tab=a" },
      });
      const url = new URL(`${ORIGIN}/settings?tab=a`);
      expect(
        signInAddressForRequest({ isRemoteRequest: true, isDataRequest: false, url, request })
      ).toBe(loginFor("/settings?tab=a"));
    });
  });
});

describe("requireSignedIn", () => {
  const signedOut = (guestLinkExpired: boolean) => ({
    isAuthenticated: false,
    user: null,
    guestLinkExpired,
    signInAddress: () => loginFor("/settings"),
  });

  function outcomeOf(
    locals: Parameters<typeof requireSignedIn>[0],
    guestScopes: Parameters<typeof requireSignedIn>[1] = null
  ): unknown {
    try {
      requireSignedIn(locals, guestScopes);
    } catch (thrown) {
      return thrown;
    }
    return undefined;
  }

  it("lets a signed-in person through", () => {
    const user = { subjectId: "s1", name: "Sam", roles: [], permissions: [] };

    expect(outcomeOf({ ...signedOut(false), isAuthenticated: true, user })).toBeUndefined();
  });

  it("does not treat a user without an authenticated session as signed in", () => {
    const user = { subjectId: "s1", name: "Sam", roles: [], permissions: [] };

    expect(outcomeOf({ ...signedOut(false), user })).toMatchObject({ status: 303 });
  });

  it("sends a signed-out visitor to the sign-in address the hooks built", () => {
    expect(outcomeOf(signedOut(false))).toMatchObject({
      status: 303,
      location: loginFor("/settings"),
    });
  });

  it("refuses a browser whose guest link has ended rather than sending it to sign in", () => {
    expect(outcomeOf(signedOut(true))).toMatchObject({
      status: 401,
      body: { code: "guest_link_expired" },
    });
  });

  describe("for a live guest", () => {
    const guest = async (permissions: string[] | null) => ({
      ...signedOut(false),
      ...(await guestLocals(permissions)),
    });
    const FORBIDDEN = {
      status: 403,
      body: { message: "Guest link cannot open this page", code: "guest_link_forbidden" },
    };

    it("passes when the grant covers every scope the section needs", async () => {
      expect(
        outcomeOf(await guest(["reports.read", "devices.read"]), ["reports.read", "devices.read"])
      ).toBeUndefined();
    });

    it("counts a readwrite grant as covering the read scope", async () => {
      expect(outcomeOf(await guest(["alerts.readwrite"]), ["alerts.read"])).toBeUndefined();
    });

    it("is refused when the grant covers only part of what the section needs", async () => {
      expect(
        outcomeOf(await guest(["reports.read"]), ["reports.read", "devices.read"])
      ).toMatchObject(FORBIDDEN);
    });

    it("is refused where no guest may open the section, even with every scope", async () => {
      expect(outcomeOf(await guest(["*"]), null)).toMatchObject(FORBIDDEN);
    });

    it("is refused, not sent to sign in, when the API read no grant for the session", async () => {
      expect(outcomeOf(await guest(null), ["alerts.read"])).toMatchObject(FORBIDDEN);
    });

    it("lets a member through a section that names guest scopes the member lacks", async () => {
      const member = { ...(await guest([])), isGuestSession: false, effectivePermissions: [] };

      expect(outcomeOf(member, ["alerts.read"])).toBeUndefined();
    });
  });
});
