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

  it("replaces claim and state, which carry a chat link", () => {
    expect(
      redactCapabilityTarget("/auth/bot/discord/finalize?claim=abc123")
    ).toBe("/auth/bot/discord/finalize?claim={claim}");
    expect(redactCapabilityTarget("/auth/bot/authorize?state=abc123")).toBe(
      "/auth/bot/authorize?state={state}"
    );
  });

  it("replaces the payload of a remote function and no other parameter of it", () => {
    expect(
      redactCapabilityTarget(
        "/_app/remote/abc/getInviteInfo?payload=Wzoic2VjcmV0Il0&x=1"
      )
    ).toBe("/_app/remote/abc/getInviteInfo?payload={payload}&x=1");
    expect(redactCapabilityTarget("/dashboard?payload=abc")).toBeUndefined();
  });

  it("redacts a capability nested in a return address and writes it back encoded", () => {
    expect(
      redactCapabilityTarget(
        "/auth/login?returnUrl=%2Fclock%2Fconfig%2Fface-secret-1"
      )
    ).toBe(`/auth/login?returnUrl=${encodeURIComponent("/clock/config/{id}")}`);
    expect(
      redactCapabilityTarget("/auth/login?returnUrl=%2Fjoin%3Ftoken%3Dabc123")
    ).toBe(
      `/auth/login?returnUrl=${encodeURIComponent("/join?token={token}")}`
    );
    expect(
      redactCapabilityTarget(
        "/x?redirect=%2Fguest%2Fsecret&next=%2Fclock%2Fsecret"
      )
    ).toBe(
      `/x?redirect=${encodeURIComponent("/guest/{code}")}&next=${encodeURIComponent("/clock/{id}")}`
    );
    expect(
      redactCapabilityTarget("/auth/login?returnUrl=%2Fdashboard")
    ).toBeUndefined();
  });

  it("replaces a return address that cannot be decoded, and does not throw on a malformed escape elsewhere", () => {
    expect(redactCapabilityTarget("/auth/login?returnUrl=%E0")).toBe(
      "/auth/login?returnUrl={returnUrl}"
    );
    expect(redactCapabilityTarget("/dashboard?%E0=1")).toBeUndefined();
    expect(redactCapabilityTarget("/dashboard?%E0=1&token=abc")).toBe(
      "/dashboard?%E0=1&token={token}"
    );
    expect(redactCapabilityTarget("/join?token=%E0")).toBe(
      "/join?token={token}"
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

describe("redactCapabilityPath on the API's credential routes", () => {
  it.each([
    [
      "/api/v4/member-invites/noc_secret/info",
      "/api/v4/member-invites/{token}/info",
    ],
    [
      "/api/v4/member-invites/noc_secret/accept",
      "/api/v4/member-invites/{token}/accept",
    ],
    ["/api/v4/alert-invites/noc_secret", "/api/v4/alert-invites/{token}"],
    [
      "/api/v4/alert-invites/noc_secret/redeem",
      "/api/v4/alert-invites/{token}/redeem",
    ],
    [
      "/api/v4/tenant-invites/noc_secret/info",
      "/api/v4/tenant-invites/{token}/info",
    ],
    ["/api/v4/me/teams/invites/noc_secret", "/api/v4/me/teams/invites/{token}"],
    [
      "/api/v4/me/teams/staff-invites/noc_secret/accept",
      "/api/v4/me/teams/staff-invites/{token}/accept",
    ],
    [
      "/api/v4/me/teams/access-links/noc_secret/approve",
      "/api/v4/me/teams/access-links/{token}/approve",
    ],
    [
      "/api/v4/chat-identity/links/pending/noc_secret",
      "/api/v4/chat-identity/links/pending/{token}",
    ],
    [
      "/api/v2/authorization/request/noc_secret",
      "/api/v2/authorization/request/{accessToken}",
    ],
  ])("replaces the credential of %s", (path, redacted) => {
    expect(redactCapabilityPath(path)).toBe(redacted);
  });

  it("leaves the literal routes beside a credential alone", () => {
    for (const path of [
      "/api/v4/member-invites",
      "/api/v4/member-invites/members",
      "/api/v4/member-invites/team-access",
      "/api/v4/member-invites/team-staff-blocks",
      "/api/v4/clockfaces",
      "/api/v4/clockfaces/starter",
      "/api/v4/clockfaces/parts",
      "/api/v4/clockfaces/preview/data",
      "/api/v4/me/teams/invites",
      "/api/v4/me/teams/7d3f0a52-0000-4000-8000-000000000000/invites",
      "/clock/config",
    ]) {
      expect(redactCapabilityPath(path), path).toBeUndefined();
    }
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
      "url.query": "token={token}",
    });
  });

  it("replace the query attribute of an outgoing call, which undici sets with its question mark", () => {
    const attributes = clientSpanAttributes(
      "http://nocturne-api:8080",
      "/api/oauth/device-info?user_code=ABCD-EFGH"
    );
    expect(attributes).toEqual({
      "url.full":
        "http://nocturne-api:8080/api/oauth/device-info?user_code={user_code}",
      "url.path": "/api/oauth/device-info",
      "http.url":
        "http://nocturne-api:8080/api/oauth/device-info?user_code={user_code}",
      "http.target": "/api/oauth/device-info?user_code={user_code}",
      "url.query": "?user_code={user_code}",
    });
    expect(JSON.stringify(attributes)).not.toContain("ABCD-EFGH");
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
