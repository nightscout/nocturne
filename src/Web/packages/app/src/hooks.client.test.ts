import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: true, building: false, dev: false, version: "test" }));
vi.mock("#lib/stores/member-storage.js", () => ({ clearIfSignedOut: vi.fn() }));

import { handleError, init } from "./hooks.client";
import { authInterceptorState } from "#lib/api/auth-interceptor.js";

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
});

describe("reloading after a chunk fails to load", () => {
  const R = 1_000_000;

  function boot() {
    const stored = new Map<string, string>();
    vi.stubGlobal("sessionStorage", {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => stored.set(key, value),
    });
    let onPreloadError!: () => void;
    const window = {
      location: { reload: vi.fn() },
      fetch: vi.fn(),
      addEventListener: vi.fn((type: string, listener: () => void) => {
        if (type === "vite:preloadError") onPreloadError = listener;
      }),
    };
    vi.stubGlobal("window", window);
    init();
    const now = vi.spyOn(Date, "now");
    return {
      reload: window.location.reload,
      failAt(time: number) {
        now.mockReturnValue(time);
        onPreloadError();
      },
    };
  }

  it("reloads on the first failure", () => {
    const { reload, failAt } = boot();
    failAt(R);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("does not reload for a failure within 10 s of a reload", () => {
    const { reload, failAt } = boot();
    failAt(R);
    failAt(R + 9_999);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("does not reload again while a page keeps retrying an import that keeps failing", () => {
    const { reload, failAt } = boot();
    failAt(R);
    for (const after of [5_000, 6_000, 8_000, 12_000]) failAt(R + after);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("reloads again for a failure after 10 s with no failure", () => {
    const { reload, failAt } = boot();
    failAt(R);
    failAt(R + 5_000);
    failAt(R + 15_000);
    expect(reload).toHaveBeenCalledTimes(2);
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
