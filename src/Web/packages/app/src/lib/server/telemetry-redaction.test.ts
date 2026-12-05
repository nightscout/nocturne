import { describe, expect, it } from "vitest";
import {
  clientSpanAttributes,
  incomingSpanAttributes,
  redactCapabilityPath,
  redactCapabilityTarget,
  redactCapabilityUrl,
  tokenRedactingInstrumentations,
} from "./telemetry-redaction";

const TOKEN = "0123456789abcdef";

describe("redactCapabilityPath", () => {
  it("replaces the token of a public page, its images and its data", () => {
    expect(redactCapabilityPath(`/${TOKEN}`)).toBe("/{token}");
    expect(redactCapabilityPath(`/${TOKEN}/card.png`)).toBe(
      "/{token}/card.png"
    );
    expect(redactCapabilityPath(`/${TOKEN}/preview.png`)).toBe(
      "/{token}/preview.png"
    );
    expect(redactCapabilityPath(`/${TOKEN}/__data.json`)).toBe(
      "/{token}/__data.json"
    );
    expect(redactCapabilityPath(`/wrapped-link/${TOKEN}`)).toBe(
      "/wrapped-link/{token}"
    );
  });

  it("replaces a token in either case, as the API reads one", () => {
    expect(redactCapabilityPath(`/${TOKEN.toUpperCase()}`)).toBe("/{token}");
  });

  it("replaces any segment after the public API prefix", () => {
    expect(redactCapabilityPath(`/api/v4/public/wrapped/${TOKEN}`)).toBe(
      "/api/v4/public/wrapped/{token}"
    );
    expect(
      redactCapabilityPath(`/api/v4/public/wrapped/${TOKEN}/images/card`)
    ).toBe("/api/v4/public/wrapped/{token}/images/card");
    expect(redactCapabilityPath("/api/v4/public/wrapped/not-a-token")).toBe(
      "/api/v4/public/wrapped/{token}"
    );
  });

  it("leaves every other path alone", () => {
    expect(redactCapabilityPath("/")).toBeUndefined();
    expect(redactCapabilityPath("/dashboard")).toBeUndefined();
    expect(redactCapabilityPath("/robots.txt")).toBeUndefined();
    expect(
      redactCapabilityPath("/_app/immutable/entry/start.js")
    ).toBeUndefined();
    expect(redactCapabilityPath("/api/v4/entries")).toBeUndefined();
    expect(redactCapabilityPath("/api/v4/public/wrapped/")).toBeUndefined();
  });
});

describe("redactCapabilityPath on the other capability routes", () => {
  it("replaces the face id of both clock routes and the clock face API", () => {
    expect(redactCapabilityPath("/clock/face-secret-1")).toBe("/clock/{id}");
    expect(redactCapabilityPath("/clock/config/face-secret-1")).toBe(
      "/clock/config/{id}"
    );
    expect(redactCapabilityPath("/clock/face-secret-1/__data.json")).toBe(
      "/clock/{id}/__data.json"
    );
    expect(
      redactCapabilityPath("/api/v4/clockfaces/face-secret-1/glucose")
    ).toBe("/api/v4/clockfaces/{id}/glucose");
  });

  it("replaces the guest code", () => {
    expect(redactCapabilityPath("/guest/guest-secret-1")).toBe("/guest/{code}");
  });

  it("matches the route name in either case, as the API does", () => {
    expect(redactCapabilityPath("/CLOCK/face-secret-1")).toBe("/CLOCK/{id}");
  });

  it("redacts wherever a doubled slash falls and keeps the path as written", () => {
    expect(redactCapabilityPath("//clock///face-secret-1//")).toBe(
      "//clock///{id}//"
    );
    expect(redactCapabilityPath("/clock//config/face-secret-1")).toBe(
      "/clock//config/{id}"
    );
    expect(redactCapabilityPath(`//${TOKEN}`)).toBe("//{token}");
    expect(redactCapabilityPath("/guest//guest-secret-1")).toBe(
      "/guest//{code}"
    );
  });

  it("leaves a route with no credential in it alone", () => {
    expect(redactCapabilityPath("/clock")).toBeUndefined();
    expect(redactCapabilityPath("/guest")).toBeUndefined();
    expect(redactCapabilityPath("/clock/")).toBeUndefined();
    expect(redactCapabilityPath("/settings/clock/face")).toBeUndefined();
  });
});

describe("redactCapabilityTarget on a credential query", () => {
  it("replaces the value of token, code and user_code and keeps the rest", () => {
    expect(redactCapabilityTarget("/join?token=abc123&x=1")).toBe(
      "/join?token={token}&x=1"
    );
    expect(redactCapabilityTarget("/auth/recovery?code=abc123")).toBe(
      "/auth/recovery?code={code}"
    );
    expect(
      redactCapabilityTarget("/oauth/device?user_code=ABCD-EFGH&y=2")
    ).toBe("/oauth/device?user_code={user_code}&y=2");
    expect(redactCapabilityTarget("/join?TOKEN=abc123&to%6Ben=def456")).toBe(
      "/join?TOKEN={token}&to%6Ben={token}"
    );
  });

  it("redacts the path and the query together", () => {
    expect(redactCapabilityTarget("/clock/face-secret-1?token=abc123")).toBe(
      "/clock/{id}?token={token}"
    );
  });

  it("leaves other parameters, names that only contain one and an empty value alone", () => {
    expect(
      redactCapabilityTarget("/join?tokens=a&mytoken=b&code_challenge=c")
    ).toBeUndefined();
    expect(redactCapabilityTarget("/join?token=&code")).toBeUndefined();
    expect(redactCapabilityTarget("/dashboard?days=7")).toBeUndefined();
  });
});

describe("redactCapabilityTarget and redactCapabilityUrl", () => {
  it("keeps the query and the origin", () => {
    expect(redactCapabilityTarget(`/${TOKEN}?x-sveltekit-invalidated=01`)).toBe(
      "/{token}?x-sveltekit-invalidated=01"
    );
    expect(
      redactCapabilityUrl(`https://wrapped.nocturne.run/${TOKEN}/card.png?v=2`)
    ).toBe("https://wrapped.nocturne.run/{token}/card.png?v=2");
    expect(
      redactCapabilityUrl("https://dev.nocturne.run/dashboard")
    ).toBeUndefined();
    expect(redactCapabilityUrl("not a url")).toBeUndefined();
  });
});

describe("span attributes", () => {
  it("replace every URL attribute of an incoming request to a public link", () => {
    const attributes = incomingSpanAttributes(
      `/${TOKEN}/card.png`,
      "wrapped.nocturne.run"
    );
    expect(attributes).toEqual({
      "http.target": "/{token}/card.png",
      "http.url": "http://wrapped.nocturne.run/{token}/card.png",
      "url.path": "/{token}/card.png",
    });
    expect(JSON.stringify(attributes)).not.toContain(TOKEN);
  });

  it("replace every URL attribute of a call to the public API", () => {
    const attributes = clientSpanAttributes(
      "http://nocturne-api:8080",
      `/api/v4/public/wrapped/${TOKEN}/images/card`
    );
    expect(attributes).toEqual({
      "url.full":
        "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "url.path": "/api/v4/public/wrapped/{token}/images/card",
      "http.url":
        "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "http.target": "/api/v4/public/wrapped/{token}/images/card",
    });
    expect(JSON.stringify(attributes)).not.toContain(TOKEN);
  });

  it("replace every URL attribute of an incoming request for a clock face and a credential query", () => {
    expect(
      incomingSpanAttributes("/clock/face-secret-1", "dev.nocturne.run")
    ).toEqual({
      "http.target": "/clock/{id}",
      "http.url": "http://dev.nocturne.run/clock/{id}",
      "url.path": "/clock/{id}",
    });
    expect(
      incomingSpanAttributes(
        "/guest/guest-secret-1?token=abc123",
        "dev.nocturne.run"
      )
    ).toEqual({
      "http.target": "/guest/{code}?token={token}",
      "http.url": "http://dev.nocturne.run/guest/{code}?token={token}",
      "url.path": "/guest/{code}",
    });
  });

  it("change nothing for a request that holds no token", () => {
    expect(
      incomingSpanAttributes("/dashboard?x=1", "dev.nocturne.run")
    ).toEqual({});
    expect(incomingSpanAttributes(undefined, undefined)).toEqual({});
    expect(
      clientSpanAttributes("http://nocturne-api:8080", "/api/v4/entries")
    ).toEqual({});
  });
});

describe("tokenRedactingInstrumentations", () => {
  const http =
    tokenRedactingInstrumentations["@opentelemetry/instrumentation-http"];
  const undici =
    tokenRedactingInstrumentations["@opentelemetry/instrumentation-undici"];

  it("redacts a clock face request and a fetch of its API", () => {
    const spans = [
      http.startIncomingSpanHook({
        url: "/clock/face-secret-1",
        headers: { host: "dev.nocturne.run" },
      }),
      undici.startSpanHook({
        origin: "http://nocturne-api:8080",
        path: "/api/v4/clockfaces/face-secret-1/data",
      }),
    ];
    for (const attributes of spans) {
      expect(Object.keys(attributes).length).toBeGreaterThan(0);
      expect(JSON.stringify(attributes)).not.toContain("face-secret-1");
    }
  });

  it("redacts the incoming page, the outgoing http call and the fetch to the public API", () => {
    const spans = [
      http.startIncomingSpanHook({
        url: `/${TOKEN}`,
        headers: { host: "wrapped.nocturne.run" },
      }),
      http.startOutgoingSpanHook({
        protocol: "http:",
        host: "nocturne-api:8080",
        path: `/api/v4/public/wrapped/${TOKEN}`,
      }),
      undici.startSpanHook({
        origin: "http://nocturne-api:8080",
        path: `/api/v4/public/wrapped/${TOKEN}/images/preview`,
      }),
    ];
    for (const attributes of spans) {
      expect(Object.keys(attributes).length).toBeGreaterThan(0);
      expect(JSON.stringify(attributes)).not.toContain(TOKEN);
    }
  });
});
