import { beforeEach, describe, expect, it, vi } from "vitest";

type SpanOptions = { attributes: Record<string, string> };

const startSpan = vi.fn((_name: string, _options: SpanOptions) => ({
  setStatus: vi.fn(),
  end: vi.fn(),
}));

vi.mock("@opentelemetry/api", () => ({
  trace: { getTracer: () => ({ startSpan }) },
  SpanStatusCode: { ERROR: 2 },
}));

const { POST } = await import("./+server");

function post(request: Request) {
  return (POST as unknown as (event: { request: Request }) => Promise<Response>)({ request });
}

const URL_UNDER_TEST = "https://acme.nocturne.run/api/otel/errors";

/**
 * A request the way a runtime hands it to the handler: Content-Length set from the body.
 * `declaredLength` overrides it to model a caller that lies.
 */
function request(body: string, declaredLength?: string): Request {
  return new Request(URL_UNDER_TEST, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "content-length": declaredLength ?? String(new TextEncoder().encode(body).byteLength),
    },
    body,
  });
}

/** A body sent as a stream, so the request carries no Content-Length. */
function chunkedRequest(payload: string): Request {
  const body = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(new TextEncoder().encode(payload));
      controller.close();
    },
  });

  return new Request(URL_UNDER_TEST, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body,
    // @ts-expect-error duplex is required by undici for a stream body
    duplex: "half",
  });
}

const REPORT = {
  message: "boom",
  stack: "at foo",
  route: "/(authenticated)/dashboard",
  errorId: "8ba6dd4d-5f0d-4a0d-9a58-6a4e4bd2c111",
};

const OVERSIZED = JSON.stringify({ ...REPORT, stack: "x".repeat(32_768) });

describe("POST /api/otel/errors", () => {
  beforeEach(() => {
    startSpan.mockClear();
  });

  it("accepts a normal report", async () => {
    const response = await post(request(JSON.stringify(REPORT)));

    expect(response.status).toBe(204);
    expect(startSpan).toHaveBeenCalledTimes(1);
  });

  it("rejects an oversized body that understates its Content-Length", async () => {
    const response = await post(request(OVERSIZED, "42"));

    expect(response.status).toBe(413);
    expect(startSpan).not.toHaveBeenCalled();
  });

  it("rejects an oversized body that declares its real length", async () => {
    const response = await post(request(OVERSIZED));

    expect(response.status).toBe(413);
    expect(startSpan).not.toHaveBeenCalled();
  });

  it("caps an oversized chunked body, which declares no length at all", async () => {
    // The cap is enforced on bytes read, so this is rejected for its size rather
    // than for the absent Content-Length.
    const response = await post(chunkedRequest(OVERSIZED));

    expect(response.status).toBe(413);
    expect(startSpan).not.toHaveBeenCalled();
  });

  it("accepts a chunked report within the cap", async () => {
    // Content-Length is never consulted: a hop that re-frames the body as chunked
    // must not turn a legitimate browser error report into a rejection. The client
    // reporter swallows failures, so this would go dark silently.
    const response = await post(chunkedRequest(JSON.stringify(REPORT)));

    expect(response.status).toBe(204);
    expect(startSpan).toHaveBeenCalledTimes(1);
  });

  it("accepts a report whose Content-Length is unparseable", async () => {
    const response = await post(request(JSON.stringify(REPORT), "not-a-number"));

    expect(response.status).toBe(204);
    expect(startSpan).toHaveBeenCalledTimes(1);
  });

  it("does not 500 on a non-string field", async () => {
    // Anonymous and internet-reachable: a caller-supplied number where a string is
    // declared must not throw inside the handler.
    const response = await post(
      request(JSON.stringify({ ...REPORT, message: 1, stack: { a: 1 }, route: [] }))
    );

    expect(response.status).toBe(204);
    expect(startSpan).toHaveBeenCalledTimes(1);
  });

  it("clamps a route id the same way message and stack are clamped", async () => {
    const long = "y".repeat(5000);
    const response = await post(
      request(
        JSON.stringify({
          ...REPORT,
          message: long,
          stack: long,
          route: `/${long}`,
        })
      )
    );

    expect(response.status).toBe(204);
    const attributes = startSpan.mock.calls[0][1].attributes;
    expect(attributes["error.message"]).toHaveLength(4096);
    expect(attributes["error.stack"]).toHaveLength(4096);
    expect(attributes["error.route"]).toHaveLength(256);
  });

  it("records the route id of a report", async () => {
    await post(request(JSON.stringify({ ...REPORT, route: "/(unauthenticated)/clock/[id]" })));

    expect(startSpan.mock.calls[0][1].attributes["error.route"]).toBe(
      "/(unauthenticated)/clock/[id]"
    );
  });

  it("stores a route only when it is made of route id characters", async () => {
    const stored = async (route: string) => {
      startSpan.mockClear();
      await post(request(JSON.stringify({ ...REPORT, route })));
      return startSpan.mock.calls[0][1].attributes["error.route"];
    };

    expect(await stored("/(authenticated)/settings/[[tab=name]]/a_b-c.d")).toBe(
      "/(authenticated)/settings/[[tab=name]]/a_b-c.d"
    );
    expect(await stored("/clock/8f14e45f-ceea-4a7a-9d6b-7f3b2f0c1a11")).toBe(
      "/clock/8f14e45f-ceea-4a7a-9d6b-7f3b2f0c1a11"
    );
    for (const refused of [
      "/clock/abc?token=x",
      "/clock/%66ace",
      "/clock/a:b",
      "/clock/a b",
      "clock/abc",
      "https://acme.nocturne.run/clock/abc",
    ]) {
      expect(await stored(refused), refused).toBe("");
    }
  });

  it("stores no URL an old client sends, nor a route that is not a route id", async () => {
    const { route: _route, ...withoutRoute } = REPORT;
    await post(
      request(
        JSON.stringify({
          ...withoutRoute,
          url: "https://acme.nocturne.run/clock/face-secret-1?token=abc&code=def",
        })
      )
    );
    await post(
      request(
        JSON.stringify({
          ...REPORT,
          route: "https://acme.nocturne.run/clock/face-secret-1",
        })
      )
    );
    await post(request(JSON.stringify({ ...REPORT, route: "/clock/face-secret-1?token=abc" })));

    expect(startSpan).toHaveBeenCalledTimes(3);
    for (const [, options] of startSpan.mock.calls) {
      expect(JSON.stringify(options.attributes)).not.toContain("face-secret-1");
      expect(JSON.stringify(options.attributes)).not.toContain("token=abc");
      expect(options.attributes["error.route"]).toBe("");
      expect(options.attributes).not.toHaveProperty("error.url");
    }
  });

  it("rejects invalid JSON", async () => {
    const response = await post(request("{not json"));

    expect(response.status).toBe(400);
    expect(startSpan).not.toHaveBeenCalled();
  });

  it("rejects a JSON body that is not an object", async () => {
    const response = await post(request("null"));

    expect(response.status).toBe(400);
    expect(startSpan).not.toHaveBeenCalled();
  });

  describe("Content-Security-Policy reports", () => {
    const attributes = (): Record<string, string> => startSpan.mock.calls[0][1].attributes;

    function cspRequest(report: Record<string, unknown>): Request {
      return new Request(URL_UNDER_TEST, {
        method: "POST",
        headers: { "Content-Type": "application/csp-report" },
        body: JSON.stringify({ "csp-report": report }),
      });
    }

    it("records a violation as a csp-violation span without an error status", async () => {
      const setStatus = vi.fn();
      startSpan.mockReturnValueOnce({ setStatus, end: vi.fn() });

      const response = await post(
        cspRequest({
          "document-uri": "https://acme.nocturne.run/reports?token=secret#frag",
          "blocked-uri": "inline",
          "violated-directive": "script-src-elem",
          "effective-directive": "script-src-elem",
          "original-policy": "script-src 'self'",
        })
      );

      expect(response.status).toBe(204);
      expect(startSpan.mock.calls[0][0]).toBe("csp-violation");
      expect(attributes()).toEqual({
        "csp.blocked_uri": "inline",
        "csp.violated_directive": "script-src-elem",
        "csp.effective_directive": "script-src-elem",
        "csp.page_area": "reports",
        "csp.source_kind": "",
      });
      expect(setStatus).not.toHaveBeenCalled();
    });

    it.each([
      ["https://acme.nocturne.run/", "home"],
      ["https://acme.nocturne.run/clock/f4ce1d?embed=1", "clock"],
      ["https://acme.nocturne.run/guest/ABCD", "guest"],
      ["https://acme.nocturne.run/ABCD", "other"],
      ["about", ""],
    ])("names the area of the page %s as %j and nothing else of it", async (uri, area) => {
      await post(cspRequest({ "document-uri": uri, "blocked-uri": "eval" }));

      expect(attributes()["csp.page_area"]).toBe(area);
      expect(JSON.stringify(attributes())).not.toMatch(/f4ce1d|ABCD|acme/);
    });

    it("knows the area of every page", async () => {
      const pages = Object.keys(import.meta.glob("/src/routes/**/+page*.svelte"))
        .map((path) => path.replace("/src/routes", "").replace(/\/\([^)]+\)/g, ""))
        .map((path) => path.split("/")[1])
        // The wrapped host shows this one, and sends no report.
        .filter((segment) => !segment.startsWith("+page") && segment !== "wrapped-link");
      expect(pages.length).toBeGreaterThan(50);

      for (const segment of new Set(pages)) {
        startSpan.mockClear();
        await post(cspRequest({ "document-uri": `https://acme.nocturne.run/${segment}/x` }));
        expect(attributes()["csp.page_area"]).toBe(segment);
      }
    });

    it.each([
      ["https://tok3n.share.nocturne.run/_app/a.js", "self"],
      ["chrome-extension://abcdef/content.js", "extension"],
      ["moz-extension", "extension"],
      ["safari-web-extension://abcdef/a.js", "extension"],
      ["webkit-masked-url://hidden/", "extension"],
      ["https://cdn.test/chrome-extension.js?session=secret", "other"],
      ["", ""],
      [undefined, ""],
    ])("names the kind of the script at %s as %j and nothing else of it", async (source, kind) => {
      await post(
        cspRequest({
          "document-uri": "https://tok3n.share.nocturne.run/",
          "blocked-uri": "eval",
          "effective-directive": "script-src",
          "source-file": source,
        })
      );

      expect(attributes()["csp.source_kind"]).toBe(kind);
      expect(JSON.stringify(attributes())).not.toMatch(/tok3n|abcdef|secret|cdn/);
    });

    it("keeps no share token from a share host in any attribute", async () => {
      await post(
        cspRequest({
          "document-uri": "https://tok3n.share.nocturne.run/?a=1",
          "blocked-uri": "https://tok3n.share.nocturne.run/assets/x.js",
          "violated-directive": "script-src-elem",
          "effective-directive": "script-src-elem",
        })
      );

      expect(JSON.stringify(attributes())).not.toContain("tok3n");
      expect(attributes()["csp.blocked_uri"]).toBe("self");
    });

    it("keeps no guest code from the path in any attribute", async () => {
      await post(
        cspRequest({
          "document-uri": "https://acme.nocturne.run/guest/ABCD",
          "blocked-uri": "https://acme.nocturne.run/guest/ABCD",
          "violated-directive": "script-src-elem",
          "effective-directive": "script-src-elem",
        })
      );

      expect(JSON.stringify(attributes())).not.toContain("ABCD");
      expect(attributes()).not.toHaveProperty("csp.document_uri");
    });

    it("replaces the token of the share host in a script's address, also where the clamp cuts", async () => {
      const script = "https://tok123.share.nocturne.run/_app/immutable/chunks/a.js:1:2";
      const frame = `Error: x\n    at f (${script})\n`;
      await post(
        request(
          JSON.stringify({
            ...REPORT,
            message: `Failed to fetch dynamically imported module: ${script}`,
            stack: `${frame.padEnd(4096 - "https://tok123.sh".length, "z")}${script}`,
          })
        )
      );

      const sent = JSON.stringify(startSpan.mock.calls);
      expect(sent).not.toContain("tok123");
      expect(sent).toContain(
        "at f (https://{token}.share.nocturne.run/_app/immutable/chunks/a.js:1:2)"
      );
    });

    it("replaces the token of another share host and keeps other origins whole", async () => {
      await post(
        cspRequest({
          "document-uri": "https://acme.nocturne.run/",
          "blocked-uri": "wss://other.share.nocturne.run/hub?token=x",
        })
      );
      await post(
        cspRequest({
          "document-uri": "https://acme.nocturne.run/",
          "blocked-uri": "https://evil.test/x.js?session=secret",
        })
      );

      expect(startSpan.mock.calls[0][1].attributes["csp.blocked_uri"]).toBe(
        "wss://{token}.share.nocturne.run"
      );
      expect(startSpan.mock.calls[1][1].attributes["csp.blocked_uri"]).toBe("https://evil.test");
    });

    it("keeps a blocked scheme keyword when the document URI cannot be parsed", async () => {
      await post(
        cspRequest({
          "document-uri": "not a url with spaces",
          "blocked-uri": "data",
        })
      );

      expect(attributes()["csp.blocked_uri"]).toBe("data");
    });

    it("clamps every reported field", async () => {
      const long = "z".repeat(5000);
      await post(cspRequest({ "violated-directive": long, "effective-directive": long }));

      expect(attributes()["csp.violated_directive"]).toHaveLength(4096);
      expect(attributes()["csp.effective_directive"]).toHaveLength(4096);
    });

    it("does not 500 on a malformed report and records nothing", async () => {
      for (const body of [
        { "csp-report": "nope" },
        { "csp-report": null },
        { "csp-report": [1] },
      ]) {
        const response = await post(
          new Request(URL_UNDER_TEST, {
            method: "POST",
            headers: { "Content-Type": "application/csp-report" },
            body: JSON.stringify(body),
          })
        );
        expect(response.status).toBe(204);
      }
      expect(startSpan).not.toHaveBeenCalled();
    });

    it("rejects a csp report that is not JSON", async () => {
      const response = await post(
        new Request(URL_UNDER_TEST, {
          method: "POST",
          headers: { "Content-Type": "application/csp-report" },
          body: "{not json",
        })
      );
      expect(response.status).toBe(400);
    });
  });
});
