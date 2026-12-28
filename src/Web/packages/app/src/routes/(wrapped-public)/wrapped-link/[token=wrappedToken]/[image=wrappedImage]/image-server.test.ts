import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  INSTANCE_KEY: undefined,
}));
vi.mock("#lib/server/api-client-factory.js", () => ({ getApiBaseUrl: () => "http://api.test" }));

const { GET } = await import("./+server");

const TOKEN = "0123456789abcdef";

function request(image: "card.png" | "preview.png", headers: Record<string, string> = {}) {
  const url = `http://web/${TOKEN}/${image}`;
  return {
    params: { token: TOKEN, image },
    request: new Request(url, {
      headers: {
        "x-forwarded-host": "wrapped.nocturne.run",
        "x-forwarded-proto": "https",
        cookie: "nocturne-at=secret",
        ...headers,
      },
    }),
    getClientAddress: () => "203.0.113.9",
  };
}

const call = (event: ReturnType<typeof request>) =>
  (GET as unknown as (e: typeof event) => Promise<Response>)(event);

let upstream: ReturnType<typeof vi.fn>;
beforeEach(() => {
  upstream = vi.fn();
  vi.stubGlobal("fetch", upstream);
});
afterEach(() => vi.unstubAllGlobals());

describe("the public image route", () => {
  it("streams the API's image with its caching and robots headers, and nothing else", async () => {
    upstream.mockResolvedValue(
      new Response("png-bytes", {
        status: 200,
        headers: {
          "content-type": "image/png",
          etag: '"abc"',
          "cache-control": "public, max-age=600",
          "x-robots-tag": "noindex, nofollow, noarchive",
          "set-cookie": "x=y",
          server: "kestrel",
        },
      })
    );

    const response = await call(request("preview.png"));

    expect(response.status).toBe(200);
    expect(await response.text()).toBe("png-bytes");
    expect(response.headers.get("content-type")).toBe("image/png");
    expect(response.headers.get("etag")).toBe('"abc"');
    expect(response.headers.get("cache-control")).toBe("public, max-age=600");
    expect(response.headers.get("x-robots-tag")).toBe("noindex, nofollow, noarchive");
    expect(response.headers.has("set-cookie")).toBe(false);
    expect(response.headers.has("server")).toBe(false);
  });

  it("asks the API for the image's format on the wrapped host, with no cookie", async () => {
    upstream.mockResolvedValue(new Response(null, { status: 404 }));
    await call(request("card.png", { "if-none-match": '"abc"', authorization: "Bearer x" }));

    const [url, init] = upstream.mock.calls[0]! as [URL, RequestInit];
    expect(String(url)).toBe(`http://api.test/api/v4/public/wrapped/${TOKEN}/images/card`);
    const headers = new Headers(init.headers);
    expect(headers.get("x-forwarded-host")).toBe("wrapped.nocturne.run");
    expect(headers.get("if-none-match")).toBe('"abc"');
    expect(headers.has("cookie")).toBe(false);
    expect(headers.has("authorization")).toBe(false);
  });

  it("passes a 304 through with its tag and no body", async () => {
    upstream.mockResolvedValue(new Response(null, { status: 304, headers: { etag: '"abc"' } }));
    const response = await call(request("card.png", { "if-none-match": '"abc"' }));
    expect(response.status).toBe(304);
    expect(response.headers.get("etag")).toBe('"abc"');
  });

  it("answers any other outcome with an empty 404", async () => {
    upstream.mockResolvedValue(new Response("problem", { status: 500 }));
    const response = await call(request("card.png"));
    expect(response.status).toBe(404);
    expect(await response.text()).toBe("");
  });

  it("answers an unreachable API or an aborted request with an empty 502", async () => {
    for (const failure of [
      new TypeError("fetch failed"),
      new DOMException("aborted", "AbortError"),
    ]) {
      upstream.mockRejectedValue(failure);
      const response = await call(request("card.png"));
      expect(response.status, failure.name).toBe(502);
      expect(await response.text(), failure.name).toBe("");
    }
  });
});
