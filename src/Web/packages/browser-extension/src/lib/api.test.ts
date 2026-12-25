import { OAuthClient } from "@nocturne/api-client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { authedHttp, REQUEST_TIMEOUT_MS } from "./api";
import { plainHttp } from "./session";

vi.mock("./session", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./session")>()),
  accessToken: async () => ({ server: "https://site.test", token: "token" }),
}));

function hangingFetch() {
  const fetch = vi.fn(
    (_url: RequestInfo, init?: RequestInit) =>
      new Promise<Response>((_resolve, reject) =>
        init?.signal?.addEventListener("abort", () => reject(init.signal?.reason))
      )
  );
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("authedHttp", () => {
  it("aborts a data read that gets no answer within the deadline", async () => {
    const deadline = new AbortController();
    const timeout = vi.spyOn(AbortSignal, "timeout").mockReturnValue(deadline.signal);
    hangingFetch();

    const read = authedHttp("https://site.test").fetch("https://site.test/api");
    await vi.waitFor(() => expect(timeout).toHaveBeenCalledWith(REQUEST_TIMEOUT_MS));
    deadline.abort(new DOMException("signal timed out", "TimeoutError"));

    await expect(read).rejects.toMatchObject({ name: "TimeoutError" });
  });

  it("gives the read sent again after a 401 its own deadline", async () => {
    const timeout = vi.spyOn(AbortSignal, "timeout");
    const fetch = vi
      .fn()
      .mockResolvedValueOnce(new Response(null, { status: 401 }))
      .mockResolvedValueOnce(new Response("[]"));
    vi.stubGlobal("fetch", fetch);

    await authedHttp("https://site.test").fetch("https://site.test/api");

    expect(fetch).toHaveBeenCalledTimes(2);
    expect(timeout).toHaveBeenCalledTimes(2);
    for (const call of fetch.mock.calls) expect(call[1].signal).toBeInstanceOf(AbortSignal);
  });

  it("still stops a read when the caller aborts it first", async () => {
    vi.spyOn(AbortSignal, "timeout").mockReturnValue(new AbortController().signal);
    hangingFetch();
    const caller = new AbortController();

    const read = authedHttp("https://site.test").fetch("https://site.test/api", {
      signal: caller.signal,
    });
    await vi.waitFor(() => expect(fetch).toHaveBeenCalled());
    caller.abort(new Error("caller"));

    await expect(read).rejects.toThrow("caller");
  });
});

describe("a token request", () => {
  it("carries no deadline, so a slow answer cannot cost the grant", async () => {
    vi.useFakeTimers();
    const timeout = vi.spyOn(AbortSignal, "timeout");
    const fetch = hangingFetch();

    let settled = false;
    const refresh = new OAuthClient("https://site.test", plainHttp()).token({
      grant_type: "refresh_token",
    });
    refresh.then(
      () => (settled = true),
      () => (settled = true)
    );
    await vi.advanceTimersByTimeAsync(REQUEST_TIMEOUT_MS * 4);

    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[0][1]?.signal).toBeUndefined();
    expect(timeout).not.toHaveBeenCalled();
    expect(settled).toBe(false);
  });
});
