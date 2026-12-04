import { describe, expect, it } from "vitest";
import {
  clientSpanAttributes,
  incomingSpanAttributes,
  redactWrappedPath,
  redactWrappedTarget,
  redactWrappedUrl,
  tokenRedactingInstrumentations,
} from "./telemetry-redaction";

const TOKEN = "0123456789abcdef";

describe("redactWrappedPath", () => {
  it("replaces the token of a public page, its images and its data", () => {
    expect(redactWrappedPath(`/${TOKEN}`)).toBe("/{token}");
    expect(redactWrappedPath(`/${TOKEN}/card.png`)).toBe("/{token}/card.png");
    expect(redactWrappedPath(`/${TOKEN}/preview.png`)).toBe("/{token}/preview.png");
    expect(redactWrappedPath(`/${TOKEN}/__data.json`)).toBe("/{token}/__data.json");
    expect(redactWrappedPath(`/wrapped-link/${TOKEN}`)).toBe("/wrapped-link/{token}");
  });

  it("replaces a token in either case, as the API reads one", () => {
    expect(redactWrappedPath(`/${TOKEN.toUpperCase()}`)).toBe("/{token}");
  });

  it("replaces any segment after the public API prefix", () => {
    expect(redactWrappedPath(`/api/v4/public/wrapped/${TOKEN}`)).toBe("/api/v4/public/wrapped/{token}");
    expect(redactWrappedPath(`/api/v4/public/wrapped/${TOKEN}/images/card`)).toBe(
      "/api/v4/public/wrapped/{token}/images/card",
    );
    expect(redactWrappedPath("/api/v4/public/wrapped/not-a-token")).toBe("/api/v4/public/wrapped/{token}");
  });

  it("leaves every other path alone", () => {
    expect(redactWrappedPath("/")).toBeUndefined();
    expect(redactWrappedPath("/dashboard")).toBeUndefined();
    expect(redactWrappedPath("/robots.txt")).toBeUndefined();
    expect(redactWrappedPath("/_app/immutable/entry/start.js")).toBeUndefined();
    expect(redactWrappedPath("/api/v4/entries")).toBeUndefined();
    expect(redactWrappedPath("/api/v4/public/wrapped/")).toBeUndefined();
  });
});

describe("redactWrappedTarget and redactWrappedUrl", () => {
  it("keeps the query and the origin", () => {
    expect(redactWrappedTarget(`/${TOKEN}?x-sveltekit-invalidated=01`)).toBe("/{token}?x-sveltekit-invalidated=01");
    expect(redactWrappedUrl(`https://wrapped.nocturne.run/${TOKEN}/card.png?v=2`)).toBe(
      "https://wrapped.nocturne.run/{token}/card.png?v=2",
    );
    expect(redactWrappedUrl("https://dev.nocturne.run/dashboard")).toBeUndefined();
    expect(redactWrappedUrl("not a url")).toBeUndefined();
  });
});

describe("span attributes", () => {
  it("replace every URL attribute of an incoming request to a public link", () => {
    const attributes = incomingSpanAttributes(`/${TOKEN}/card.png`, "wrapped.nocturne.run");
    expect(attributes).toEqual({
      "http.target": "/{token}/card.png",
      "http.url": "http://wrapped.nocturne.run/{token}/card.png",
      "url.path": "/{token}/card.png",
    });
    expect(JSON.stringify(attributes)).not.toContain(TOKEN);
  });

  it("replace every URL attribute of a call to the public API", () => {
    const attributes = clientSpanAttributes("http://nocturne-api:8080", `/api/v4/public/wrapped/${TOKEN}/images/card`);
    expect(attributes).toEqual({
      "url.full": "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "url.path": "/api/v4/public/wrapped/{token}/images/card",
      "http.url": "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "http.target": "/api/v4/public/wrapped/{token}/images/card",
    });
    expect(JSON.stringify(attributes)).not.toContain(TOKEN);
  });

  it("change nothing for a request that holds no token", () => {
    expect(incomingSpanAttributes("/dashboard?x=1", "dev.nocturne.run")).toEqual({});
    expect(incomingSpanAttributes(undefined, undefined)).toEqual({});
    expect(clientSpanAttributes("http://nocturne-api:8080", "/api/v4/entries")).toEqual({});
  });
});

describe("tokenRedactingInstrumentations", () => {
  const http = tokenRedactingInstrumentations["@opentelemetry/instrumentation-http"];
  const undici = tokenRedactingInstrumentations["@opentelemetry/instrumentation-undici"];

  it("redacts the incoming page, the outgoing http call and the fetch to the public API", () => {
    const spans = [
      http.startIncomingSpanHook({ url: `/${TOKEN}`, headers: { host: "wrapped.nocturne.run" } }),
      http.startOutgoingSpanHook({ protocol: "http:", host: "nocturne-api:8080", path: `/api/v4/public/wrapped/${TOKEN}` }),
      undici.startSpanHook({ origin: "http://nocturne-api:8080", path: `/api/v4/public/wrapped/${TOKEN}/images/preview` }),
    ];
    for (const attributes of spans) {
      expect(Object.keys(attributes).length).toBeGreaterThan(0);
      expect(JSON.stringify(attributes)).not.toContain(TOKEN);
    }
  });
});
