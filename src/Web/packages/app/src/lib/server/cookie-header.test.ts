import { describe, expect, it, vi } from "vitest";
import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";
import { createServerHttpClient, type ServerHttpClientOptions } from "./api-client-factory";
import { cookieHeader } from "./cookie-header";

describe("cookieHeader", () => {
  it("leaves out a cookie with no value, and is null when none has one", () => {
    expect(
      cookieHeader([
        ["a", "1"],
        ["b", undefined],
        ["c", ""],
        ["d", "2"],
      ])
    ).toBe("a=1; d=2");
    expect(cookieHeader([["a", undefined]])).toBeNull();
  });

  it("keeps a value that could end its cookie inside it", () => {
    expect(cookieHeader([["a", 'x; b=y,"z"\r\n\\é🙂']])).toBe(
      "a=x%3B%20b=y%2C%22z%22%0D%0A%5C%C3%A9%F0%9F%99%82"
    );
  });

  it.each([
    ["a JWT", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln-_bmF0dXJl"],
    ["base64", "CfDJ8N+a/b=="],
    ["a token whose second encoding the API still has to undo", "CfDJ8N%2Ba%2Fb%3D%3D"],
  ])("changes nothing in %s", (_what, value) => {
    expect(cookieHeader([["a", value]])).toBe(`a=${value}`);
  });
});

describe("the cookies the server client forwards", () => {
  const VALUE = "a; other=b";
  const forwarded: [string, ServerHttpClientOptions][] = [
    [AUTH_COOKIE_NAMES.accessToken, { accessToken: VALUE }],
    [AUTH_COOKIE_NAMES.refreshToken, { refreshToken: VALUE }],
    [AUTH_COOKIE_NAMES.guestSession, { guestSessionToken: VALUE }],
    [AUTH_COOKIE_NAMES.platformAccess, { platformAccessToken: VALUE }],
    [AUTH_COOKIE_NAMES.recoverySession, { recoverySessionToken: VALUE }],
    [AUTH_COOKIE_NAMES.trustedDevice, { trustedDeviceToken: VALUE }],
    [
      AUTH_COOKIE_NAMES.pendingIdentityLink,
      { pendingIdentityLink: { name: AUTH_COOKIE_NAMES.pendingIdentityLink, value: VALUE } },
    ],
  ];

  it.each(forwarded)(
    "sends the value of %s as one cookie, whatever it holds",
    async (name, options) => {
      const fetchFn = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => new Response());
      await createServerHttpClient(fetchFn, options).fetch("http://api.test/");

      expect(new Headers(fetchFn.mock.calls[0]?.[1]?.headers).get("Cookie")).toBe(
        `${name}=a%3B%20other=b`
      );
    }
  );
});

it("answers a read whose auth cookie comes after the response is made", async () => {
  const error = vi.spyOn(console, "error").mockImplementation(() => {});
  const refuse = () => {
    throw new Error("Cannot use `cookies.set(...)` after the response has been generated");
  };
  const fetchFn = async () =>
    new Response("answer", {
      headers: { "Set-Cookie": `${AUTH_COOKIE_NAMES.accessToken}=rotated; Path=/` },
    });

  const response = await createServerHttpClient(fetchFn, {
    responseCookies: { set: refuse, delete: refuse },
  }).fetch("http://api.test/");

  expect(await response.text()).toBe("answer");
  expect(error).toHaveBeenCalledOnce();
});
