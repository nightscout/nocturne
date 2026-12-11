import { describe, it, expect, vi, beforeEach } from "vitest";

// Force browser mode so redirectToLogin runs its real logic — the node stub
// sets browser=false to skip DOM side-effects, which would short-circuit it.
vi.mock("$app/env", () => ({
  browser: true,
  building: false,
  dev: false,
  version: "test",
}));

import {
  authInterceptorState,
  createAuthenticatedFetch,
  createRemoteSignInFetch,
} from "./auth-interceptor";

function stubLocation(hostname: string, pathname = "/", search = "") {
  const location = { hostname, pathname, search, href: "" };
  vi.stubGlobal("window", { location });
  return location;
}

function on(hostname: string, pathname: string, search: string) {
  const location = { hostname, pathname, search, href: `https://${hostname}${pathname}${search}` };
  vi.stubGlobal("window", { location });
  return location;
}

function answering(body: unknown) {
  return vi.fn(async () => Response.json(body));
}

const REFUSED = { type: "error", error: { status: 401, message: "Unauthorized" } };

describe("authInterceptorState.redirectToLogin", () => {
  beforeEach(() => {
    authInterceptorState.reset();
    vi.unstubAllGlobals();
  });

  it("does NOT redirect public share-host viewers to login on 401", () => {
    // A share-link visitor is anonymous by design; a 401 on a category the tenant
    // didn't share must not bounce them to a login they can't complete.
    const location = stubLocation("k7m2q9x4r3wt.share.nocturne.run");
    authInterceptorState.redirectToLogin();
    expect(location.href).toBe("");
  });

  it("does NOT redirect a public year-in-review viewer to login on 401", () => {
    const location = stubLocation("wrapped.nocturne.run");
    authInterceptorState.setBaseDomain("nocturne.run");
    authInterceptorState.redirectToLogin();
    expect(location.href).toBe("");
  });

  it("still redirects normal tenant-host visitors to login on 401", () => {
    const location = stubLocation("rhys.nocturne.run");
    authInterceptorState.redirectToLogin();
    expect(location.href).toContain("/auth/login?returnUrl=");
  });

  it("does NOT redirect guest sessions (existing exemption preserved)", () => {
    const location = stubLocation("rhys.nocturne.run");
    authInterceptorState.setGuestSession(true);
    authInterceptorState.redirectToLogin();
    expect(location.href).toBe("");
  });
});

describe("createRemoteSignInFetch", () => {
  beforeEach(() => {
    authInterceptorState.reset();
    vi.unstubAllGlobals();
  });

  it("sends a person whose command is refused with 401 to sign in, keeping the page they were on", async () => {
    const location = on("rhys.nocturne.run", "/settings/account", "?tab=passkeys");

    const response = await createRemoteSignInFetch(answering(REFUSED))("/_app/remote/abc123/add", { method: "POST" });

    expect(location.href).toBe(`/auth/login?returnUrl=${encodeURIComponent("/settings/account?tab=passkeys")}`);
    expect(await response.json()).toEqual(REFUSED);
  });

  it("sends a person whose form is refused with 401 to sign in, keeping the page they were on", async () => {
    const location = on(
      "rhys.nocturne.run",
      "/oauth/consent",
      "?client_id=app&scope=glucose.read"
    );

    await createRemoteSignInFetch(answering(REFUSED))(
      "/_app/remote/def456/consentForm",
      {
        method: "POST",
        headers: {
          "Content-Type": "application/x-sveltekit-formdata",
          "x-sveltekit-pathname": "/oauth/consent",
          "x-sveltekit-search": "?client_id=app&scope=glucose.read",
        },
        body: new Blob(["form"]),
      }
    );

    expect(location.href).toBe(
      `/auth/login?returnUrl=${encodeURIComponent("/oauth/consent?client_id=app&scope=glucose.read")}`
    );
  });

  it("leaves a browser whose guest link has ended on the page, where the refusal says so", async () => {
    const location = on("rhys.nocturne.run", "/reports", "");
    const expired = {
      type: "error",
      error: {
        status: 401,
        message: "Guest link expired",
        code: "guest_link_expired",
      },
    };

    const response = await createRemoteSignInFetch(answering(expired))(
      "/_app/remote/abc123/add",
      { method: "POST" }
    );

    expect(location.href).toBe("https://rhys.nocturne.run/reports");
    expect(await response.json()).toEqual(expired);
  });

  it("leaves a share-host viewer on the page when a command is refused with 401", async () => {
    const location = on("k7m2q9x4r3wt.share.nocturne.run", "/", "");

    await createRemoteSignInFetch(answering(REFUSED))("/_app/remote/abc123/add", { method: "POST" });

    expect(location.href).toBe("https://k7m2q9x4r3wt.share.nocturne.run/");
  });

  it("leaves a sign-in or recovery page to answer its own refusal", async () => {
    const location = on("rhys.nocturne.run", "/auth/recovery/passkey", "?username=sam");

    await createRemoteSignInFetch(answering(REFUSED))("/_app/remote/abc123/registerComplete", { method: "POST" });

    expect(location.href).toBe("https://rhys.nocturne.run/auth/recovery/passkey?username=sam");
  });

  it("sends a person linking a bot account to sign in when their session has ended", async () => {
    const location = on("rhys.nocturne.run", "/auth/bot/authorize", "?token=abc");

    await createRemoteSignInFetch(answering(REFUSED))("/_app/remote/abc123/claimLink", { method: "POST" });

    expect(location.href).toBe(`/auth/login?returnUrl=${encodeURIComponent("/auth/bot/authorize?token=abc")}`);
  });

  it("stays on the page for a command refused with another status", async () => {
    const location = on("rhys.nocturne.run", "/calendar", "");

    await createRemoteSignInFetch(answering({ type: "error", error: { status: 403, message: "Forbidden" } }))(
      "/_app/remote/abc123/add",
      { method: "POST" },
    );

    expect(location.href).toBe("https://rhys.nocturne.run/calendar");
  });

  it("leaves a query and any other request to their own handling", async () => {
    const location = on("rhys.nocturne.run", "/calendar", "");

    await createRemoteSignInFetch(answering(REFUSED))("/_app/remote/abc123/get?payload=x");
    await createRemoteSignInFetch(answering(REFUSED))("/api/otel/errors", { method: "POST" });

    expect(location.href).toBe("https://rhys.nocturne.run/calendar");
  });
});

describe("createAuthenticatedFetch", () => {
  beforeEach(() => {
    authInterceptorState.reset();
    vi.unstubAllGlobals();
  });

  const status = (code: number) =>
    vi.fn(async () => new Response(null, { status: code }));

  it("sends a person whose API call is refused with 401 to sign in, keeping the page they were on", async () => {
    const location = on("rhys.nocturne.run", "/reports", "?days=14");

    const response = await createAuthenticatedFetch(status(401))(
      "/api/v4/entries"
    );

    expect(location.href).toBe(
      `/auth/login?returnUrl=${encodeURIComponent("/reports?days=14")}`
    );
    expect(response.status).toBe(401);
  });

  it.each(["/api/auth/session", "/api/local-auth/login"])(
    "leaves a refusal from %s to its caller",
    async (url) => {
      const location = on("rhys.nocturne.run", "/reports", "");

      await createAuthenticatedFetch(status(401))(url);

      expect(location.href).toBe("https://rhys.nocturne.run/reports");
    }
  );

  it("stays on the page for a call refused with another status", async () => {
    const location = on("rhys.nocturne.run", "/reports", "");

    await createAuthenticatedFetch(status(403))("/api/v4/entries");

    expect(location.href).toBe("https://rhys.nocturne.run/reports");
  });

  it("writes nothing to the console", async () => {
    on("rhys.nocturne.run", "/reports", "");
    const log = vi.spyOn(console, "log").mockImplementation(() => {});

    await createAuthenticatedFetch(status(401))("/api/v4/entries");

    expect(log).not.toHaveBeenCalled();
    log.mockRestore();
  });
});
