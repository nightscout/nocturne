import { describe, expect, it } from "vitest";
import { isAnonymousHost, isWrappedHost, isWrappedToken, wrappedLinkPath } from "./wrapped-host";

const TOKEN = "0123456789abcdef";

describe("isWrappedHost", () => {
  it("matches the reserved label on the base domain exactly, ports and case aside", () => {
    expect(isWrappedHost("wrapped.nocturne.run", "nocturne.run")).toBe(true);
    expect(isWrappedHost("Wrapped.Nocturne.Run:443", "nocturne.run")).toBe(true);
    expect(isWrappedHost("wrapped.nocturne.localhost:1612", "nocturne.localhost:1612")).toBe(true);
  });

  it("is no other host, including a base domain that itself starts with the label", () => {
    expect(isWrappedHost("wrapped.example.com", "wrapped.example.com")).toBe(false);
    expect(isWrappedHost("rhys.wrapped.example.com", "wrapped.example.com")).toBe(false);
    expect(isWrappedHost("wrapped.wrapped.example.com", "wrapped.example.com")).toBe(true);
    expect(isWrappedHost("x.wrapped.nocturne.run", "nocturne.run")).toBe(false);
    expect(isWrappedHost("wrapped.nocturne.run.evil.test", "nocturne.run")).toBe(false);
    expect(isWrappedHost("wrappedx.nocturne.run", "nocturne.run")).toBe(false);
    expect(isWrappedHost("wrapped.nocturne.run", null)).toBe(false);
    expect(isWrappedHost(null, "nocturne.run")).toBe(false);
  });
});

describe("isAnonymousHost", () => {
  it("is a share host or the wrapped host", () => {
    expect(isAnonymousHost(`${TOKEN}.share.nocturne.run`, "nocturne.run")).toBe(true);
    expect(isAnonymousHost("wrapped.nocturne.run", "nocturne.run")).toBe(true);
    expect(isAnonymousHost("rhys.nocturne.run", "nocturne.run")).toBe(false);
    expect(isAnonymousHost("nocturne.run", "nocturne.run")).toBe(false);
  });
});

describe("isWrappedToken", () => {
  it("takes 16 lowercase Crockford base32 characters only", () => {
    expect(isWrappedToken(TOKEN)).toBe(true);
    expect(isWrappedToken("0123456789ABCDEF")).toBe(false);
    expect(isWrappedToken("0123456789abcdei")).toBe(false);
    expect(isWrappedToken("0123456789abcdeu")).toBe(false);
    expect(isWrappedToken("0123456789abcde")).toBe(false);
    expect(isWrappedToken("0123456789abcdefg")).toBe(false);
  });
});

describe("wrappedLinkPath", () => {
  it("maps a token and its two images under the public route", () => {
    expect(wrappedLinkPath(`/${TOKEN}`)).toBe(`/wrapped-link/${TOKEN}`);
    expect(wrappedLinkPath(`/${TOKEN}/card.png`)).toBe(`/wrapped-link/${TOKEN}/card.png`);
    expect(wrappedLinkPath(`/${TOKEN}/preview.png`)).toBe(`/wrapped-link/${TOKEN}/preview.png`);
  });

  it("leaves every other path alone", () => {
    for (const path of [
      "/",
      "/settings",
      "/wrapped",
      "/_app/immutable/x.js",
      `/${TOKEN}/other.png`,
      `/${TOKEN}/card.png/x`,
      "/robots.txt",
      `/wrapped-link/${TOKEN}`,
    ]) {
      expect(wrappedLinkPath(path), path).toBeUndefined();
    }
  });
});
