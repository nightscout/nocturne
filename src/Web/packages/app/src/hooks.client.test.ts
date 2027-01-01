import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";

const build = vi.hoisted(() => ({ version: "build-1" }));

vi.mock("$app/env", () => ({
  browser: true,
  building: false,
  dev: false,
  get version() {
    return build.version;
  },
}));
vi.mock("#lib/stores/member-storage.js", () => ({ clearIfSignedOut: vi.fn() }));

import { page } from "$app/state";
import { handleError, init } from "./hooks.client";
import { SHOWN_ADDRESS_HEADER } from "#lib/navigation/sign-in-address.js";
import { authInterceptorState } from "#lib/api/auth-interceptor.js";
import { lateSignIn } from "#lib/components/auth/late-sign-in.svelte.js";
import { registerCodesOnScreen } from "#lib/components/auth/unsaved-sign-in.js";

afterEach(() => {
  authInterceptorState.reset();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("client init", () => {
  it("sends a person whose command is refused with 401 to sign in, keeping the page they were on", async () => {
    const location = {
      hostname: "rhys.nocturne.run",
      pathname: "/trackers",
      search: "?id=7",
      href: "https://rhys.nocturne.run/trackers?id=7",
    };
    const window = {
      location,
      fetch: vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
        Response.json({ type: "error", error: { status: 401, message: "Unauthorized" } })
      ),
      addEventListener: vi.fn(),
    };
    vi.stubGlobal("window", window);

    await init();
    await window.fetch("/_app/remote/abc123/complete", { method: "POST" });

    expect(location.href).toBe(`/auth/login?returnUrl=${encodeURIComponent("/trackers?id=7")}`);
  });

  it("names the address that the browser shows in a request for page data", async () => {
    const origin = "https://rhys.nocturne.run";
    const before = page.url;
    page.url = new URL(`${origin}/settings/account?linked=success`);
    onTestFinished(() => {
      page.url = before;
    });
    const fetch = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      Response.json({})
    );
    const location = new URL(`${origin}/settings/account`);
    const window = { location, fetch, addEventListener: vi.fn() };
    vi.stubGlobal("window", window);

    await init();
    await window.fetch(`${origin}/settings/account/__data.json?linked=success`, {});

    expect(new Headers(fetch.mock.calls[0]![1]?.headers).get(SHOWN_ADDRESS_HEADER)).toBe(
      "/settings/account"
    );
  });
});

describe("the plan of a setup guide link", () => {
  it("is out of the address before the app starts, so no return address holds it", async () => {
    const stored = new Map<string, string>();
    vi.stubGlobal("sessionStorage", {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => stored.set(key, value),
    });
    const location = {
      pathname: "/setup",
      search: "?step=path",
      hash: "#plan=dexcom",
    };
    const history = {
      state: null,
      replaceState: vi.fn((_state: unknown, _title: string, address: string) => {
        location.hash = new URL(address, "https://x.test").hash;
      }),
    };
    vi.stubGlobal("window", { location, history, fetch: vi.fn(), addEventListener: vi.fn() });

    await init();

    expect(history.replaceState).toHaveBeenCalledWith(null, "", "/setup?step=path");
    expect(location.hash).toBe("");
    expect([...stored.values()].join()).toContain("dexcom");
  });
});

describe("reloading after a chunk fails to load", () => {
  const MISSING =
    "Failed to fetch dynamically imported module: https://x.test/_app/immutable/a.1.js";
  const OTHER = "Failed to fetch dynamically imported module: https://x.test/_app/immutable/b.2.js";
  const CSS = "Unable to preload CSS for /_app/immutable/assets/a.1.css";
  const WEBKIT = "Importing a module script failed.";

  let stored: Map<string, string>;

  /** Starts a page load. The storage outlives it, as a tab's does across a reload. */
  function boot() {
    vi.stubGlobal("sessionStorage", {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => stored.set(key, value),
    });
    let onPreloadError!: (event: Event) => void;
    const window = {
      location: { reload: vi.fn() },
      fetch: vi.fn(),
      addEventListener: vi.fn((type: string, listener: (event: Event) => void) => {
        if (type === "vite:preloadError") onPreloadError = listener;
      }),
    };
    vi.stubGlobal("window", window);
    init();
    const failWith = (payload: unknown) =>
      onPreloadError(Object.assign(new Event("vite:preloadError"), { payload }));
    return {
      reload: window.location.reload,
      failWith,
      fail: (message: string) => failWith(new Error(message)),
    };
  }

  beforeEach(() => {
    stored = new Map();
    build.version = "build-1";
  });

  afterEach(() => {
    while (lateSignIn.recoveryCodes.length > 0) lateSignIn.dismiss();
    lateSignIn.dismissRecoveryEnrolment();
  });

  it("reloads on the first failure", () => {
    const { reload, fail } = boot();
    fail(MISSING);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("reloads once for a chunk that is still missing, however many page loads fail on it", () => {
    const first = boot();
    first.fail(MISSING);
    const reloads = [first.reload];
    for (let load = 0; load < 3; load++) {
      const next = boot();
      next.fail(MISSING);
      next.fail(MISSING);
      reloads.push(next.reload);
    }
    expect(reloads.map((reload) => reload.mock.calls.length)).toEqual([1, 0, 0, 0]);
  });

  it("reloads once more for a chunk at a different URL", () => {
    const first = boot();
    first.fail(MISSING);
    const next = boot();
    next.fail(OTHER);
    next.fail(OTHER);
    next.fail(MISSING);
    expect(next.reload).toHaveBeenCalledOnce();
  });

  it.each([
    ["a CSS chunk", CSS],
    ["a message with no URL", WEBKIT],
  ])("reloads once for %s", (_kind, message) => {
    const first = boot();
    first.fail(message);
    const next = boot();
    next.fail(message);
    expect(first.reload).toHaveBeenCalledOnce();
    expect(next.reload).not.toHaveBeenCalled();
  });

  it("keys a payload that is not an Error by its text", () => {
    const first = boot();
    first.failWith("gone");
    const next = boot();
    next.failWith("gone");
    next.failWith("elsewhere");
    expect(first.reload).toHaveBeenCalledOnce();
    expect(next.reload).toHaveBeenCalledOnce();
  });

  it("reloads once for each build the tab runs, even when the message names no URL", () => {
    const first = boot();
    first.fail(WEBKIT);
    build.version = "build-2";
    const next = boot();
    next.fail(WEBKIT);
    next.fail(WEBKIT);
    expect(next.reload).toHaveBeenCalledOnce();
  });

  it("does not reload while first recovery codes wait to be saved, and reloads for the failure after they are", async () => {
    const { reload, fail } = boot();
    await lateSignIn.land(["AAAAA-BBBBB"]);

    fail(MISSING);

    expect(reload).not.toHaveBeenCalled();
    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);
    lateSignIn.dismiss();
    fail(MISSING);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("does not reload while a recovery enrolment address is held", () => {
    const { reload, fail } = boot();
    lateSignIn.holdRecoveryEnrolment("/auth/recovery/passkey?username=alex");

    fail(MISSING);

    expect(reload).not.toHaveBeenCalled();
    expect(lateSignIn.recoveryEnrolment).toBe("/auth/recovery/passkey?username=alex");
  });

  it("does not reload while first recovery codes show on screen, and reloads once they do not", () => {
    const { reload, fail } = boot();
    const clear = registerCodesOnScreen();

    fail(MISSING);
    expect(reload).not.toHaveBeenCalled();

    clear();
    fail(MISSING);
    expect(reload).toHaveBeenCalledOnce();
  });
});

describe("client error reports", () => {
  const report = (routeId: string | null = "/(authenticated)/dashboard") =>
    handleError({
      kind: "unexpected",
      error: new Error("boom"),
      status: 500,
      message: "Internal Error",
      event: { route: { id: routeId } },
    } as never);

  const bodyOf = (sent: ReturnType<typeof vi.fn>) =>
    String((sent.mock.calls[0] as unknown as [string, RequestInit])[1].body);

  function at(wrappedHost: boolean) {
    const sent = vi.fn(async () => new Response(null, { status: 204 }));
    vi.stubGlobal("fetch", sent);
    vi.stubGlobal("window", {
      location: { href: "https://wrapped.nocturne.run/0123456789abcdef" },
    });
    vi.stubGlobal("document", {
      documentElement: {
        hasAttribute: (name: string) => wrappedHost && name === "data-wrapped-host",
      },
    });
    vi.spyOn(console, "error").mockImplementation(() => {});
    return sent;
  }

  it("are sent from the app", async () => {
    const sent = at(false);
    await report();
    expect(sent).toHaveBeenCalledWith(
      "/api/otel/errors",
      expect.objectContaining({ method: "POST" })
    );
  });

  it("name the page by its route id and carry no URL, so a clock face id never leaves the browser", async () => {
    const sent = at(false);
    vi.stubGlobal("window", {
      location: {
        href: "https://rhys.nocturne.run/clock/face-secret-1?token=abc",
      },
    });

    await report("/(unauthenticated)/clock/[id]");

    const body = bodyOf(sent);
    expect(JSON.parse(body)).toMatchObject({
      route: "/(unauthenticated)/clock/[id]",
    });
    expect(JSON.parse(body)).not.toHaveProperty("url");
    expect(body).not.toContain("face-secret-1");
    expect(body).not.toContain("token=abc");
  });

  it("name the route, not the page address, in the message and the stack", async () => {
    const sent = at(false);
    vi.stubGlobal("window", {
      location: {
        href: "https://rhys.nocturne.run/clock/face-secret-1?x=1",
        origin: "https://rhys.nocturne.run",
        pathname: "/clock/face-secret-1",
        search: "?x=1",
      },
    });
    const error = new Error("failed at /clock/face-secret-1");
    error.stack = [
      "Error: boom",
      "    at https://rhys.nocturne.run/clock/face-secret-1:10:5",
      "    at https://rhys.nocturne.run/clock/face-secret-1?x=1:2:3",
    ].join("\n");

    await handleError({
      kind: "unexpected",
      error,
      status: 500,
      message: "Internal Error",
      event: { route: { id: "/(unauthenticated)/clock/[id]" } },
    } as never);

    const body = bodyOf(sent);
    expect(body).not.toContain("face-secret-1");
    expect(JSON.parse(body).message).toBe("failed at /(unauthenticated)/clock/[id]");
    expect(JSON.parse(body).stack).toContain("at /(unauthenticated)/clock/[id]:10:5");
  });

  it("name the page as [page] in the message and the stack when there is no route", async () => {
    const sent = at(false);
    vi.stubGlobal("window", {
      location: {
        href: "https://rhys.nocturne.run/guest/guest-secret-1",
        origin: "https://rhys.nocturne.run",
        pathname: "/guest/guest-secret-1",
        search: "",
      },
    });
    const error = new Error("at https://rhys.nocturne.run/guest/guest-secret-1");

    await handleError({
      kind: "unexpected",
      error,
      status: 500,
      message: "Internal Error",
      event: { route: { id: null } },
    } as never);

    expect(bodyOf(sent)).not.toContain("guest-secret-1");
    expect(JSON.parse(bodyOf(sent)).message).toBe("at [page]");
  });

  it("send no route when the error came before routing", async () => {
    const sent = at(false);

    await report(null);

    expect(JSON.parse(bodyOf(sent))).not.toHaveProperty("route");
    expect(JSON.parse(bodyOf(sent))).not.toHaveProperty("url");
  });

  it("are never sent from the wrapped host, whose URL is the link's token", async () => {
    const sent = at(true);
    const shown = await report();
    expect(sent).not.toHaveBeenCalled();
    expect(shown).toMatchObject({ message: "boom" });
  });
});
