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
    const location = { hostname: "rhys.nocturne.run", pathname: "/trackers", search: "?id=7", href: "https://rhys.nocturne.run/trackers?id=7" };
    const window = {
      location,
      fetch: vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => Response.json({ type: "error", error: { status: 401, message: "Unauthorized" } })),
      addEventListener: vi.fn(),
    };
    vi.stubGlobal("window", window);

    await init();
    await window.fetch("/_app/remote/abc123/complete", { method: "POST" });

    expect(location.href).toBe(`/auth/login?returnUrl=${encodeURIComponent("/trackers?id=7")}`);
  });
});

describe("client error reports", () => {
  const report = () =>
    handleError({ kind: "unexpected", error: new Error("boom"), status: 500, message: "Internal Error", event: {} } as never);

  function at(wrappedHost: boolean) {
    const sent = vi.fn(async () => new Response(null, { status: 204 }));
    vi.stubGlobal("fetch", sent);
    vi.stubGlobal("window", { location: { href: "https://wrapped.nocturne.run/0123456789abcdef" } });
    vi.stubGlobal("document", { documentElement: { hasAttribute: (name: string) => wrappedHost && name === "data-wrapped-host" } });
    vi.spyOn(console, "error").mockImplementation(() => {});
    return sent;
  }

  it("are sent from the app", async () => {
    const sent = at(false);
    await report();
    expect(sent).toHaveBeenCalledWith("/api/otel/errors", expect.objectContaining({ method: "POST" }));
  });

  it("are never sent from the wrapped host, whose URL is the link's token", async () => {
    const sent = at(true);
    const shown = await report();
    expect(sent).not.toHaveBeenCalled();
    expect(shown).toMatchObject({ message: "boom" });
  });
});
