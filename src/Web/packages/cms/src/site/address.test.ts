import { describe, expect, it } from "vitest";
import {
  isDomain,
  isSiteAddress,
  normaliseSite,
  pageSlug,
  siteRefusal,
  siteUrl,
} from "./address.js";

describe("normaliseSite", () => {
  it.each([
    ["  Example.COM ", "example.com"],
    ["https://rhys.nocturne.run/reports/agp?x=1", "rhys.nocturne.run"],
    ["http://example.com.", "example.com"],
    ["example.com#top", "example.com"],
    ["example.com:8443", "example.com:8443"],
    ["https://example.com.:8443/setup", "example.com:8443"],
    ["https://example.com:443/", "example.com"],
    ["http://example.com:80", "example.com"],
  ])("reads %j as %j", (value, expected) => {
    expect(normaliseSite(value)).toBe(expected);
  });

  it.each([
    ["Rhys", "rhys.nocturne.run"],
    ["https://rhys.nocturne.run/settings", "rhys.nocturne.run"],
    ["health.example.com", "health.example.com"],
    ["", ""],
    ["-rhys", "-rhys"],
  ])("with a base domain, reads %j as %j", (value, expected) => {
    expect(normaliseSite(value, "nocturne.run")).toBe(expected);
  });
});

describe("isDomain", () => {
  it.each(["example.com", "rhys.nocturne.run", "a-b.example.org"])("accepts %j", (value) => {
    expect(isDomain(value)).toBe(true);
  });

  it.each(["localhost", "example.com:8443", "192.168.1.1", "-a.example.com", "example.123"])(
    "refuses %j",
    (value) => {
      expect(isDomain(value)).toBe(false);
    }
  );
});

describe("isSiteAddress", () => {
  it.each(["example.com", "example.com:8443", "example.com:1", "example.com:65535"])(
    "accepts %j",
    (value) => expect(isSiteAddress(value)).toBe(true)
  );

  it.each([
    "example.com:",
    "example.com:0",
    "example.com:65536",
    "example.com:pw",
    "example.com:8443:1",
    "192.168.1.1:8443",
    "localhost:1612",
  ])("refuses %j", (value) => expect(isSiteAddress(value)).toBe(false));
});

describe("siteRefusal", () => {
  it.each([
    ["192.168.1.5", "ip"],
    ["https://192.168.1.5:8443/setup", "ip"],
    ["[fe80::1]:8443", "ip"],
    ["::1", "ip"],
    ["http://example.com:8080", "http"],
    ["http://example.com", undefined],
    ["http://example.com:80", undefined],
    ["https://example.com:8443", undefined],
    ["example.com:pw", "port"],
    ["example.com:", "port"],
    ["https://example.com:0/setup", "port"],
    ["example.com:65536", "port"],
    ["http://example.com:65536", "port"],
    ["example.com:8443:1", "port"],
    ["192.168.1.5:65536", "ip"],
    ["sam:pw", undefined],
    ["sam", undefined],
    ["", undefined],
  ])("says of %j %j", (value, expected) => expect(siteRefusal(value)).toBe(expected));
});

describe("siteUrl", () => {
  it("tags the address with the docs page", () => {
    expect(
      siteUrl("example.com", "/settings/connectors", "link", "installation/lost-env-file")
    ).toBe(
      "https://example.com/settings/connectors?utm_source=docs&utm_medium=link&utm_content=installation%2Flost-env-file"
    );
  });

  it("keeps a query the path has", () => {
    expect(siteUrl("example.com", "alerts?tab=1", "markdown", "alerts")).toBe(
      "https://example.com/alerts?tab=1&utm_source=docs&utm_medium=markdown&utm_content=alerts"
    );
  });
});

describe("pageSlug", () => {
  it.each([
    ["/docs", "/docs", "overview"],
    ["/docs/", "/docs", "overview"],
    ["/docs/installation/move-server", "/docs", "installation/move-server"],
    ["/nocturne/docs/alerts/", "/nocturne/docs", "alerts"],
    ["/guides/connect-loop-to-nocturne", "/guides", "connect-loop-to-nocturne"],
  ])("reads %j under %j as %j", (pathname, root, expected) => {
    expect(pageSlug(pathname, root)).toBe(expected);
  });
});
