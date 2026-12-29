import { CREDENTIAL_ROUTES } from "@nocturne/api-client/credential-routes";
import { describe, expect, it, vi } from "vitest";
import {
  clientSpanAttributes,
  incomingSpanAttributes,
  redactCapabilityPath,
  redactCapabilityTarget,
  redactCapabilityText,
  redactCapabilityUrl,
  redactShareHosts,
  capabilityRedactingInstrumentations,
} from "./telemetry-redaction";

const TOKEN = "0123456789abcdef";

describe("redactCapabilityPath", () => {
  it("replaces the token of a public page, its images and its data", () => {
    expect(redactCapabilityPath(`/${TOKEN}`)).toBe("/{token}");
    expect(redactCapabilityPath(`/${TOKEN}/card.png`)).toBe("/{token}/card.png");
    expect(redactCapabilityPath(`/${TOKEN}/preview.png`)).toBe("/{token}/preview.png");
    expect(redactCapabilityPath(`/${TOKEN}/__data.json`)).toBe("/{token}/__data.json");
    expect(redactCapabilityPath(`/wrapped-link/${TOKEN}`)).toBe("/wrapped-link/{token}");
  });

  it("replaces a token in either case, as the API reads one", () => {
    expect(redactCapabilityPath(`/${TOKEN.toUpperCase()}`)).toBe("/{token}");
  });

  it("replaces any segment after the public API prefix", () => {
    expect(redactCapabilityPath(`/api/v4/public/wrapped/${TOKEN}`)).toBe(
      "/api/v4/public/wrapped/{token}"
    );
    expect(redactCapabilityPath(`/api/v4/public/wrapped/${TOKEN}/images/card`)).toBe(
      "/api/v4/public/wrapped/{token}/images/card"
    );
    expect(redactCapabilityPath("/api/v4/public/wrapped/not-a-token")).toBe(
      "/api/v4/public/wrapped/{token}"
    );
  });

  it("leaves every other path alone", () => {
    expect(redactCapabilityPath("/")).toBeUndefined();
    expect(redactCapabilityPath("/dashboard")).toBeUndefined();
    expect(redactCapabilityPath("/robots.txt")).toBeUndefined();
    expect(redactCapabilityPath("/_app/immutable/entry/start.js")).toBeUndefined();
    expect(redactCapabilityPath("/api/v4/entries")).toBeUndefined();
    expect(redactCapabilityPath("/api/v4/public/wrapped/")).toBeUndefined();
  });
});

describe("redactCapabilityPath on the other capability routes", () => {
  it("replaces the face id of both clock routes and the clock face API", () => {
    expect(redactCapabilityPath("/clock/face-secret-1")).toBe("/clock/{id}");
    expect(redactCapabilityPath("/clock/config/face-secret-1")).toBe("/clock/config/{id}");
    expect(redactCapabilityPath("/clock/face-secret-1/__data.json")).toBe(
      "/clock/{id}/__data.json"
    );
    expect(redactCapabilityPath("/api/v4/clockfaces/face-secret-1/glucose")).toBe(
      "/api/v4/clockfaces/{id}/glucose"
    );
  });

  it("replaces the guest code", () => {
    expect(redactCapabilityPath("/guest/guest-secret-1")).toBe("/guest/{code}");
  });

  it("matches the route name in either case, as the API does", () => {
    expect(redactCapabilityPath("/CLOCK/face-secret-1")).toBe("/CLOCK/{id}");
  });

  it("redacts wherever a doubled slash falls and keeps the path as written", () => {
    expect(redactCapabilityPath("//clock///face-secret-1//")).toBe("//clock///{id}//");
    expect(redactCapabilityPath("/clock//config/face-secret-1")).toBe("/clock//config/{id}");
    expect(redactCapabilityPath(`//${TOKEN}`)).toBe("//{token}");
    expect(redactCapabilityPath("/guest//guest-secret-1")).toBe("/guest//{code}");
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
    expect(redactCapabilityTarget("/join?token=abc123&x=1")).toBe("/join?token={token}&x=1");
    expect(redactCapabilityTarget("/auth/recovery?code=abc123")).toBe("/auth/recovery?code={code}");
    expect(redactCapabilityTarget("/oauth/device?user_code=ABCD-EFGH&y=2")).toBe(
      "/oauth/device?user_code={user_code}&y=2"
    );
    expect(redactCapabilityTarget("/join?TOKEN=abc123&to%6Ben=def456")).toBe(
      "/join?TOKEN={token}&to%6Ben={token}"
    );
  });

  it("replaces claim and state, which carry a chat link", () => {
    expect(redactCapabilityTarget("/auth/bot/discord/finalize?claim=abc123")).toBe(
      "/auth/bot/discord/finalize?claim={claim}"
    );
    expect(redactCapabilityTarget("/auth/bot/authorize?state=abc123")).toBe(
      "/auth/bot/authorize?state={state}"
    );
  });

  it("replaces the payload of a remote function and no other parameter of it", () => {
    expect(
      redactCapabilityTarget("/_app/remote/abc/getInviteInfo?payload=Wzoic2VjcmV0Il0&x=1")
    ).toBe("/_app/remote/abc/getInviteInfo?payload={payload}&x=1");
    expect(redactCapabilityTarget("/dashboard?payload=abc")).toBeUndefined();
  });

  it("redacts a capability nested in a return address and writes it back encoded", () => {
    expect(redactCapabilityTarget("/auth/login?returnUrl=%2Fclock%2Fconfig%2Fface-secret-1")).toBe(
      `/auth/login?returnUrl=${encodeURIComponent("/clock/config/{id}")}`
    );
    expect(redactCapabilityTarget("/auth/login?returnUrl=%2Fjoin%3Ftoken%3Dabc123")).toBe(
      `/auth/login?returnUrl=${encodeURIComponent("/join?token={token}")}`
    );
    expect(redactCapabilityTarget("/x?redirect=%2Fguest%2Fsecret&next=%2Fclock%2Fsecret")).toBe(
      `/x?redirect=${encodeURIComponent("/guest/{code}")}&next=${encodeURIComponent("/clock/{id}")}`
    );
    expect(redactCapabilityTarget("/auth/login?returnUrl=%2Fdashboard")).toBeUndefined();
  });

  it("replaces a return address that cannot be decoded, and does not throw on a malformed escape elsewhere", () => {
    expect(redactCapabilityTarget("/auth/login?returnUrl=%E0")).toBe(
      "/auth/login?returnUrl={returnUrl}"
    );
    expect(redactCapabilityTarget("/dashboard?%E0=1")).toBeUndefined();
    expect(redactCapabilityTarget("/dashboard?%E0=1&token=abc")).toBe(
      "/dashboard?%E0=1&token={token}"
    );
    expect(redactCapabilityTarget("/join?token=%E0")).toBe("/join?token={token}");
  });

  it("redacts the path and the query together", () => {
    expect(redactCapabilityTarget("/clock/face-secret-1?token=abc123")).toBe(
      "/clock/{id}?token={token}"
    );
  });

  it("leaves other parameters, names that only contain one and an empty value alone", () => {
    expect(redactCapabilityTarget("/join?tokens=a&mytoken=b&code_challenge=c")).toBeUndefined();
    expect(redactCapabilityTarget("/join?token=&code")).toBeUndefined();
    expect(redactCapabilityTarget("/dashboard?days=7")).toBeUndefined();
  });
});

describe("redactCapabilityPath on the API's credential routes", () => {
  it.each([
    ["/api/v4/member-invites/noc_secret/info", "/api/v4/member-invites/{token}/info"],
    ["/api/v4/member-invites/noc_secret/accept", "/api/v4/member-invites/{token}/accept"],
    ["/api/v4/alert-invites/noc_secret", "/api/v4/alert-invites/{token}"],
    ["/api/v4/alert-invites/noc_secret/redeem", "/api/v4/alert-invites/{token}/redeem"],
    ["/api/v4/tenant-invites/noc_secret/info", "/api/v4/tenant-invites/{token}/info"],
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
    ["/api/v2/authorization/request/noc_secret", "/api/v2/authorization/request/{accessToken}"],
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

describe("the route list of the API", () => {
  it("is redacted whole, whatever routes it holds", () => {
    expect(CREDENTIAL_ROUTES.length).toBeGreaterThan(10);
    for (const { path } of CREDENTIAL_ROUTES) {
      const requested = path.replaceAll("*", "any").replaceAll(/\{\w+\}/g, "secret-1");
      expect(redactCapabilityPath(requested), path).toBe(path.replaceAll("*", "any"));
      expect(redactCapabilityPath(`${requested}/below`), path).toBe(
        `${path.replaceAll("*", "any")}/below`
      );
    }
  });

  it("needs no change here for a route, an exception or a parameter added to it", async () => {
    vi.resetModules();
    vi.doMock("@nocturne/api-client/credential-routes", () => ({
      CREDENTIAL_ROUTES: [
        { path: "/api/v9/*/new/{ticket}/{proof}", except: ["list"] },
        { path: "/api/v9/*/new/{ticket}", except: ["Mine"] },
      ],
      CREDENTIAL_QUERY_PARAMETERS: ["brandNew"],
      RETURN_ADDRESS_PARAMETERS: ["goTo"],
    }));
    try {
      const { redactCapabilityTarget: redact } = await import("./telemetry-redaction");
      expect(redact("/api/v9/a/new/s1")).toBe("/api/v9/a/new/{ticket}");
      expect(redact("/api/v9/a/new/s1/s2/x")).toBe("/api/v9/a/new/{ticket}/{proof}/x");
      expect(redact("/api/v9/a/new/s1/list")).toBe("/api/v9/a/new/{ticket}/list");
      expect(redact("/api/v9/a/new/mine")).toBeUndefined();
      expect(redact("/x?BRANDNEW=s1&goto=%2Fapi%2Fv9%2Fa%2Fnew%2Fs1")).toBe(
        `/x?BRANDNEW={brandNew}&goto=${encodeURIComponent("/api/v9/a/new/{ticket}")}`
      );
    } finally {
      vi.doUnmock("@nocturne/api-client/credential-routes");
      vi.resetModules();
    }
  });
});

describe("an escaped route name", () => {
  it("is the name, and the path is kept as written", () => {
    expect(redactCapabilityPath("/%63lock/face-secret-1")).toBe("/%63lock/{id}");
    expect(redactCapabilityPath("/clock/c%6Fnfig/face-secret-1")).toBe("/clock/c%6Fnfig/{id}");
    expect(redactCapabilityPath("/clock/c%6Fnfig")).toBeUndefined();
    expect(redactCapabilityPath("/api/v2/authorizatio%6E/request/s1")).toBe(
      "/api/v2/authorizatio%6E/request/{accessToken}"
    );
    expect(redactCapabilityPath(`/%30${TOKEN.slice(1)}`)).toBe("/{token}");
    expect(redactCapabilityPath("/clock/%E0secret-1")).toBe("/clock/{id}");
    expect(redactCapabilityPath("/%E0/x")).toBeUndefined();
    expect(redactCapabilityTarget("/_app/remot%65/abc/get?payload=s1")).toBe(
      "/_app/remot%65/abc/get?payload={payload}"
    );
  });
});

describe("a public share's host", () => {
  const SHARE = "secret-1.share.example.com";
  const REDACTED = "{token}.share.example.com";

  it("is redacted anywhere in a text, once", () => {
    expect(redactShareHosts(`wss://${SHARE}:8443/x`)).toBe(`wss://${REDACTED}:8443/x`);
    expect(redactShareHosts("SECRET-1.Share.example.com")).toBe("{token}.Share.example.com");
    expect(redactShareHosts("https%3A%2F%2Fsecret-1.share.example.com")).toBe(
      "https%3A%2F%2F{token}.share.example.com"
    );
    expect(redactShareHosts(redactShareHosts(SHARE))).toBe(REDACTED);
    for (const host of ["share.example.com", "acme.example.com", "acme.shared.example.com"]) {
      expect(redactShareHosts(host)).toBe(host);
    }
  });

  it("is redacted in a URL with no other credential, and in a return address", () => {
    expect(redactCapabilityUrl(`https://${SHARE}/reports?days=7`)).toBe(
      `https://${REDACTED}/reports?days=7`
    );
    expect(redactCapabilityUrl(`https://${SHARE}/clock/s1`)).toBe(`https://${REDACTED}/clock/{id}`);
    expect(
      redactCapabilityTarget(`/x?next=${encodeURIComponent(`https://${SHARE}/clock/s1`)}`)
    ).toBe(`/x?next=${encodeURIComponent(`https://${REDACTED}/clock/{id}`)}`);
  });

  it.each([
    { host: SHARE },
    { host: "web:5173", "x-forwarded-host": SHARE },
    { host: "web:5173", "x-forwarded-host": [`${SHARE}:443`, "b"] },
    { host: "web:5173", "x-forwarded-host": `${SHARE}, proxy.example.com` },
    { host: "web:5173", forwarded: `for=192.0.2.1;host="${SHARE}:443";proto=https` },
  ])("replaces the server address of an incoming span: %o", (headers) => {
    expect(incomingSpanAttributes("/reports", headers)).toEqual({ "server.address": REDACTED });
    const both = incomingSpanAttributes("/clock/s1", headers);
    expect(both["server.address"]).toBe(REDACTED);
    expect(both["http.target"]).toBe("/clock/{id}");
    expect(JSON.stringify(both)).not.toContain("secret-1");
  });

  it("is redacted in every attribute of an outgoing call to it", () => {
    expect(clientSpanAttributes(`https://${SHARE}:8443/`, "/api/v4/status?x=1")).toEqual({
      "url.full": `https://${REDACTED}:8443/api/v4/status?x=1`,
      "url.path": "/api/v4/status",
      "url.query": "?x=1",
      "http.url": `https://${REDACTED}:8443/api/v4/status?x=1`,
      "http.target": "/api/v4/status?x=1",
      "server.address": REDACTED,
    });
  });
});

describe("redactCapabilityText", () => {
  it("keeps the line and column of a frame, and finds the credential before them", () => {
    expect(redactCapabilityText(`at https://h.example/${TOKEN}:10:5`)).toBe(
      "at https://h.example/{token}:10:5"
    );
    expect(redactCapabilityText("at (https://h.example/clock/s1:10:5)")).toBe(
      "at (https://h.example/clock/{id}:10:5)"
    );
    expect(redactCapabilityText("at https://h.example/clock/config:10")).toBe(
      "at https://h.example/clock/config:10"
    );
    expect(redactCapabilityText("wss://h.example:8443/clock/s1")).toBe(
      "wss://h.example:8443/clock/{id}"
    );
  });

  it("replaces the credentials of every address in a text and keeps the rest", () => {
    expect(
      redactCapabilityText(
        "Not found: /clock/s1/typo\n at f (https://s1.share.example.com/_app/a.js:1:2), " +
          "GET 'http://api:8080/api/v4/clockfaces/s1/data?token=s1' then src/lib/a.ts and s1.share.example.com"
      )
    ).toBe(
      "Not found: /clock/{id}/typo\n at f (https://{token}.share.example.com/_app/a.js:1:2), " +
        "GET 'http://api:8080/api/v4/clockfaces/{id}/data?token={token}' then src/lib/a.ts and {token}.share.example.com"
    );
  });
});

describe("return addresses nested in each other", () => {
  it("are replaced whole past the limit", () => {
    let address = "/join?token=secret-1";
    for (let i = 0; i < 400; i++) {
      address = `/a?next=${i < 6 ? encodeURIComponent(address) : address}`;
    }
    const redacted = redactCapabilityTarget(address);
    expect(redacted).not.toContain("secret-1");
    expect(redacted!.length).toBeLessThan(200);
  });
});

describe("redactCapabilityTarget and redactCapabilityUrl", () => {
  it("keeps the query and the origin", () => {
    expect(redactCapabilityTarget(`/${TOKEN}?x-sveltekit-invalidated=01`)).toBe(
      "/{token}?x-sveltekit-invalidated=01"
    );
    expect(redactCapabilityUrl(`https://wrapped.nocturne.run/${TOKEN}/card.png?v=2`)).toBe(
      "https://wrapped.nocturne.run/{token}/card.png?v=2"
    );
    expect(redactCapabilityUrl("https://dev.nocturne.run/dashboard")).toBeUndefined();
    expect(redactCapabilityUrl("not a url")).toBeUndefined();
  });
});

describe("span attributes", () => {
  it("replace every URL attribute of an incoming request to a public link", () => {
    const attributes = incomingSpanAttributes(`/${TOKEN}/card.png`, {
      host: "wrapped.nocturne.run",
    });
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
      "url.full": "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "url.path": "/api/v4/public/wrapped/{token}/images/card",
      "http.url": "http://nocturne-api:8080/api/v4/public/wrapped/{token}/images/card",
      "http.target": "/api/v4/public/wrapped/{token}/images/card",
    });
    expect(JSON.stringify(attributes)).not.toContain(TOKEN);
  });

  it("replace every URL attribute of an incoming request for a clock face and a credential query", () => {
    expect(incomingSpanAttributes("/clock/face-secret-1", { host: "dev.nocturne.run" })).toEqual({
      "http.target": "/clock/{id}",
      "http.url": "http://dev.nocturne.run/clock/{id}",
      "url.path": "/clock/{id}",
    });
    expect(
      incomingSpanAttributes("/guest/guest-secret-1?token=abc123", { host: "dev.nocturne.run" })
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
      "url.full": "http://nocturne-api:8080/api/oauth/device-info?user_code={user_code}",
      "url.path": "/api/oauth/device-info",
      "http.url": "http://nocturne-api:8080/api/oauth/device-info?user_code={user_code}",
      "http.target": "/api/oauth/device-info?user_code={user_code}",
      "url.query": "?user_code={user_code}",
    });
    expect(JSON.stringify(attributes)).not.toContain("ABCD-EFGH");
  });

  it("change nothing for a request that holds no token", () => {
    expect(incomingSpanAttributes("/dashboard?x=1", { host: "dev.nocturne.run" })).toEqual({});
    expect(incomingSpanAttributes(undefined, {})).toEqual({});
    expect(clientSpanAttributes("http://nocturne-api:8080", "/api/v4/entries")).toEqual({});
  });
});

describe("the tokens a chat platform takes in its path", () => {
  it("replaces a Telegram bot token, in a call and in a file address", () => {
    expect(redactCapabilityPath("/bot123456:AAF-x_1/sendMessage")).toBe("/{token}/sendMessage");
    expect(redactCapabilityPath("/bot123456%3AAAF-x_1/getMe")).toBe("/{token}/getMe");
    expect(redactCapabilityPath("/file/bot123456:AAF-x_1/photos/1.jpg")).toBe(
      "/file/{token}/photos/1.jpg"
    );
  });

  it("replaces a Discord webhook and interaction token and keeps the rest", () => {
    expect(redactCapabilityPath("/api/v10/webhooks/1100/aW50ZXI/messages/@original")).toBe(
      "/api/v10/webhooks/1100/{token}/messages/@original"
    );
    expect(redactCapabilityPath("/api/webhooks/1100/aW50ZXI")).toBe("/api/webhooks/1100/{token}");
    expect(redactCapabilityPath("/api/v10/interactions/1100/aW50ZXI/callback")).toBe(
      "/api/v10/interactions/1100/{token}/callback"
    );
  });

  it("replaces a Slack response token and keeps the rest", () => {
    expect(redactCapabilityPath("/commands/T0MJR11A4/21974584944/yk1S9ndf35Q1")).toBe(
      "/commands/T0MJR11A4/21974584944/{token}"
    );
    expect(redactCapabilityPath("/actions/T0MJR11A4/21974584944/yk1S9ndf35Q1")).toBe(
      "/actions/T0MJR11A4/21974584944/{token}"
    );
    expect(redactCapabilityPath("/services/T0MJR11A4/B024BE7LH/yk1S9ndf35Q1")).toBe(
      "/services/T0MJR11A4/B024BE7LH/{token}"
    );
  });

  it("leaves a path that only looks alike", () => {
    expect(redactCapabilityPath("/services/list/all/items")).toBeUndefined();
    expect(redactCapabilityPath("/bots/list")).toBeUndefined();
    expect(redactCapabilityPath("/api/v4/webhooks/settings/list")).toBeUndefined();
  });
});

describe("capabilityRedactingInstrumentations", () => {
  const http = capabilityRedactingInstrumentations["@opentelemetry/instrumentation-http"];
  const undici = capabilityRedactingInstrumentations["@opentelemetry/instrumentation-undici"];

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
