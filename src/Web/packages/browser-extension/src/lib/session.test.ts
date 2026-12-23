import { describe, expect, it } from "vitest";
import { needsRefresh, originPattern, sameConnection, serverOrigin, type Link } from "./session";

const link: Link = {
  server: "https://rhys.nocturne.run",
  clientId: "client",
  accessToken: "access",
  refreshToken: "refresh",
  expiresAt: 1_000_000,
  linkedAt: 500,
};

describe("serverOrigin", () => {
  it("takes the origin of an address, adding https when none is typed", () => {
    expect(serverOrigin("rhys.nocturne.run")).toBe("https://rhys.nocturne.run");
    expect(serverOrigin("  https://rhys.nocturne.run/dashboard?x=1 ")).toBe(
      "https://rhys.nocturne.run"
    );
    expect(serverOrigin("http://192.168.1.20:1612")).toBe("http://192.168.1.20:1612");
  });

  it("refuses what is not a web address", () => {
    expect(serverOrigin("")).toBeNull();
    expect(serverOrigin("ftp://example.com")).toBeNull();
    expect(serverOrigin("https://")).toBeNull();
  });
});

describe("originPattern", () => {
  it("names the host without its port, which Firefox match patterns cannot hold", () => {
    expect(originPattern("https://dev.nocturne.test:64304")).toBe("https://dev.nocturne.test/*");
    expect(originPattern("http://localhost:1612")).toBe("http://localhost/*");
    expect(originPattern("https://ns.example.com")).toBe("https://ns.example.com/*");
  });
});

describe("needsRefresh", () => {
  it("refreshes a minute before the access token expires", () => {
    expect(needsRefresh(link, 1_000_000 - 60_001)).toBe(false);
    expect(needsRefresh(link, 1_000_000 - 60_000)).toBe(true);
  });
});

describe("sameConnection", () => {
  it("is the same connection after a refresh writes new tokens", () => {
    expect(
      sameConnection(link, { ...link, accessToken: "new", refreshToken: "new", expiresAt: 2 })
    ).toBe(true);
  });

  it("is a new connection for another link or none", () => {
    expect(sameConnection(link, { ...link, linkedAt: 600 })).toBe(false);
    expect(sameConnection(link, { ...link, server: "https://other.nocturne.run" })).toBe(false);
    expect(sameConnection(link, null)).toBe(false);
  });
});
