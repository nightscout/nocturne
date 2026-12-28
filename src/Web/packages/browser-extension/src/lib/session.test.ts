import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  accessToken,
  needsRefresh,
  NotLinkedError,
  readLink,
  REFRESH_TIMEOUT_MS,
  originPattern,
  sameConnection,
  serverOrigin,
  unlink,
  type Link,
} from "./session";

const link: Link = {
  server: "https://rhys.nocturne.run",
  clientId: "client",
  accessToken: "access",
  refreshToken: "refresh",
  expiresAt: 1_000_000,
  linkedAt: 500,
};

describe("serverOrigin", () => {
  it("takes the origin of an address, adding https when none is typed", () => {
    expect(serverOrigin("rhys.nocturne.run")).toBe("https://rhys.nocturne.run");
    expect(serverOrigin("  https://rhys.nocturne.run/dashboard?x=1 ")).toBe(
      "https://rhys.nocturne.run"
    );
    expect(serverOrigin("http://192.168.1.20:1612")).toBe("http://192.168.1.20:1612");
  });

  it("refuses what is not a web address", () => {
    expect(serverOrigin("")).toBeNull();
    expect(serverOrigin("ftp://example.com")).toBeNull();
    expect(serverOrigin("https://")).toBeNull();
  });
});

describe("originPattern", () => {
  it("names the host without its port, which Firefox match patterns cannot hold", () => {
    expect(originPattern("https://dev.nocturne.test:64304")).toBe("https://dev.nocturne.test/*");
    expect(originPattern("http://localhost:1612")).toBe("http://localhost/*");
    expect(originPattern("https://ns.example.com")).toBe("https://ns.example.com/*");
  });
});

describe("needsRefresh", () => {
  it("refreshes a minute before the access token expires", () => {
    expect(needsRefresh(link, 1_000_000 - 60_001)).toBe(false);
    expect(needsRefresh(link, 1_000_000 - 60_000)).toBe(true);
  });
});

describe("sameConnection", () => {
  it("is the same connection after a refresh writes new tokens", () => {
    expect(
      sameConnection(link, { ...link, accessToken: "new", refreshToken: "new", expiresAt: 2 })
    ).toBe(true);
  });

  it("is a new connection for another link or none", () => {
    expect(sameConnection(link, { ...link, linkedAt: 600 })).toBe(false);
    expect(sameConnection(link, { ...link, server: "https://other.nocturne.run" })).toBe(false);
    expect(sameConnection(link, null)).toBe(false);
  });
});

describe("accessToken", () => {
  /** Every deadline asked for, in order; aborting one is the time passing. */
  let deadlines: AbortController[];
  let presented: (string | null)[];
  let signedOut: (string | null)[];
  let stored: Record<string, unknown>;

  const pass = (deadline: AbortController) =>
    deadline.abort(new DOMException("signal timed out", "TimeoutError"));

  const hang = (init?: RequestInit) =>
    new Promise<Response>((_resolve, reject) =>
      init?.signal?.addEventListener("abort", () => reject(init.signal?.reason))
    );

  function site(answer: (attempt: number, init?: RequestInit) => Promise<Response>) {
    vi.stubGlobal("fetch", async (url: RequestInfo, init?: RequestInit) => {
      const sent = new URLSearchParams(String(init?.body));
      if (String(url).endsWith("/revoke")) {
        signedOut.push(sent.get("token"));
        return new Response(null, { status: 200 });
      }
      presented.push(sent.get("refresh_token"));
      return answer(presented.length, init);
    });
  }

  const newPair = async () =>
    Response.json({ access_token: "new-access", refresh_token: "new-refresh", expires_in: 3600 });

  beforeEach(() => {
    deadlines = [];
    presented = [];
    signedOut = [];
    vi.spyOn(AbortSignal, "timeout").mockImplementation((ms) => {
      expect(ms).toBe(REFRESH_TIMEOUT_MS);
      const deadline = new AbortController();
      deadlines.push(deadline);
      return deadline.signal;
    });
    stored = { link: { ...link, expiresAt: 0 } };
    vi.stubGlobal("chrome", {
      storage: {
        local: {
          get: async () => ({ ...stored }),
          set: async (values: Record<string, unknown>) => void Object.assign(stored, values),
          remove: async (key: string) => void delete stored[key],
        },
      },
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("gives up on a refresh that never answers, keeps the link, and refreshes with the same token next time", async () => {
    site((attempt, init) => (attempt === 1 ? hang(init) : newPair()));

    const first = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    pass(deadlines[1]);
    await expect(first).rejects.toMatchObject({ name: "TimeoutError" });
    expect(await readLink()).toMatchObject({ refreshToken: "refresh" });
    expect((await readLink())?.needsRelink).toBeUndefined();

    expect(await accessToken()).toEqual({ server: link.server, token: "new-access" });
    expect(presented).toEqual(["refresh", "refresh"]);
    expect(await readLink()).toMatchObject({
      accessToken: "new-access",
      refreshToken: "new-refresh",
    });
  });

  it("does not hold a reader behind a refresh that never answers", async () => {
    site((_attempt, init) => hang(init));

    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    const reader = accessToken();
    await vi.waitFor(() => expect(deadlines).toHaveLength(3));
    pass(deadlines[2]);

    await expect(reader).rejects.toMatchObject({ name: "TimeoutError" });
    expect(presented).toHaveLength(1);
    pass(deadlines[1]);
    await expect(refresh).rejects.toMatchObject({ name: "TimeoutError" });
  });

  it("lets a waiting reader use the token a slow refresh brings", async () => {
    let answer = () => {};
    site(() => new Promise((resolve) => (answer = () => void newPair().then(resolve))));

    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    const reader = accessToken();
    await vi.waitFor(() => expect(deadlines).toHaveLength(3));
    answer();

    expect(await Promise.all([refresh, reader])).toEqual(
      Array(2).fill({ server: link.server, token: "new-access" })
    );
    expect(presented).toHaveLength(1);
  });

  it("stays disconnected when a refresh ends after the disconnect, and signs out the token it brought", async () => {
    let answer = () => {};
    site(() => new Promise((resolve) => (answer = () => void newPair().then(resolve))));

    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    await unlink();
    expect(signedOut).toEqual(["refresh"]);
    answer();

    await expect(refresh).rejects.toBeInstanceOf(NotLinkedError);
    expect(await readLink()).toBeNull();
    expect(signedOut).toEqual(["refresh", "new-refresh"]);
  });

  it("signs out the new token when the disconnect comes while the refresh stores it", async () => {
    let answer = () => {};
    site(() => new Promise((resolve) => (answer = () => void newPair().then(resolve))));
    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));

    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    const read = vi.spyOn(chrome.storage.local, "get").mockImplementationOnce(async () => {
      const before = { ...stored };
      await held;
      return before;
    });
    answer();
    await vi.waitFor(() => expect(read).toHaveBeenCalledTimes(1));
    const disconnect = unlink();
    await new Promise((resolve) => setTimeout(resolve, 20));
    release();
    await Promise.all([refresh, disconnect]);

    expect(await readLink()).toBeNull();
    expect(signedOut).toEqual(["new-refresh"]);
  });

  it("stays disconnected when the disconnect makes the site refuse the refresh", async () => {
    let answer = () => {};
    site(
      () =>
        new Promise(
          (resolve) =>
            (answer = () => resolve(Response.json({ error: "invalid_grant" }, { status: 400 })))
        )
    );

    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    await unlink();
    answer();

    await expect(refresh).rejects.toBeInstanceOf(NotLinkedError);
    expect(await readLink()).toBeNull();
  });

  it("keeps a new connection made while a refresh of the old one runs", async () => {
    let answer = () => {};
    site(() => new Promise((resolve) => (answer = () => void newPair().then(resolve))));

    const refresh = accessToken();
    await vi.waitFor(() => expect(presented).toHaveLength(1));
    const again: Link = { ...link, accessToken: "again", refreshToken: "again", linkedAt: 900 };
    stored.link = again;
    answer();

    await expect(refresh).rejects.toBeInstanceOf(NotLinkedError);
    expect(await readLink()).toEqual(again);
    expect(signedOut).toEqual(["new-refresh"]);
  });

  it("forgets the link when the site does not answer the sign-out", async () => {
    vi.stubGlobal("fetch", (_url: RequestInfo, init?: RequestInit) => hang(init));

    const disconnect = unlink();
    await vi.waitFor(() => expect(deadlines).toHaveLength(1));
    expect(await readLink()).toBeNull();
    pass(deadlines[0]);

    await expect(disconnect).resolves.toBeUndefined();
  });
});
