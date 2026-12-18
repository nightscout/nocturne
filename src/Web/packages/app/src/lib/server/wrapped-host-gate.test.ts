import { describe, expect, it } from "vitest";
import { wrappedHostAllows } from "./wrapped-host-gate";

const PAGE_ROUTE = "/(wrapped-public)/wrapped-link/[token=wrappedToken]";
const at = (
  isWrappedHost: boolean,
  requestPathname: string,
  routeId: string | null = null,
  method = "GET"
) => wrappedHostAllows({ isWrappedHost, requestPathname, routeId, isRemoteRequest: false, method });
const remote = (requestPathname: string, routeId: string | null, method = "POST") =>
  wrappedHostAllows({
    isWrappedHost: true,
    requestPathname,
    routeId,
    isRemoteRequest: true,
    method,
  });

describe("wrappedHostAllows on the wrapped host", () => {
  it("serves its own routes, the build assets and reads of the public API prefix", () => {
    expect(at(true, "/0123456789abcdef", PAGE_ROUTE)).toBe(true);
    expect(at(true, "/0123456789abcdef/__data.json", PAGE_ROUTE)).toBe(true);
    expect(at(true, "/robots.txt", "/(wrapped-public)/robots.txt")).toBe(true);
    expect(at(true, "/_app/immutable/entry/start.js")).toBe(true);
    expect(at(true, "/api/v4/public/wrapped/0123456789abcdef")).toBe(true);
    expect(at(true, "/api/v4/public/wrapped/0123456789abcdef/images/card", null, "HEAD")).toBe(
      true
    );
  });

  it("refuses every app page, remote function and other API path", () => {
    expect(at(true, "/", "/(authenticated)")).toBe(false);
    expect(at(true, "/settings", "/(authenticated)/settings")).toBe(false);
    expect(at(true, "/wrapped", "/(authenticated)/wrapped")).toBe(false);
    expect(at(true, "/auth/login", "/(unauthenticated)/auth/login")).toBe(false);
    expect(at(true, "/share/unavailable", "/(unauthenticated)/share/unavailable")).toBe(false);
    expect(at(true, "/api/otel/errors", "/api/otel/errors", "POST")).toBe(false);
    expect(at(true, "/_app/remote/abc/getStory")).toBe(false);
    expect(at(true, "/api/v4/entries")).toBe(false);
    expect(at(true, "/api/v1/entries.json")).toBe(false);
    expect(at(true, "/api/v4/public/wrapped/0123456789abcdef", null, "POST")).toBe(false);
    expect(at(true, "/nowhere")).toBe(false);
  });

  it("refuses a remote call whatever route its pathname header resolved to", () => {
    expect(remote("/_app/remote/abc/markSetupComplete", null)).toBe(false);
    expect(remote("/_app/remote/abc/markSetupComplete", PAGE_ROUTE)).toBe(false);
    expect(remote("/_app/remote/abc/getStory", PAGE_ROUTE, "GET")).toBe(false);
  });

  // The public page's route id is in the API's PageRouteIds.All only because every page is; its
  // viewers are not counted.
  it("refuses the page-view beacon, from the public page or a direct post", () => {
    expect(remote("/_app/remote/abc/recordPageView", PAGE_ROUTE)).toBe(false);
    expect(at(true, "/api/v4/telemetry/page-view", null, "POST")).toBe(false);
  });
});

describe("wrappedHostAllows on any other host", () => {
  it("refuses the public routes and the public API prefix", () => {
    expect(at(false, "/0123456789abcdef", PAGE_ROUTE)).toBe(false);
    expect(at(false, "/robots.txt", "/(wrapped-public)/robots.txt")).toBe(false);
    expect(at(false, "/api/v4/public/wrapped/0123456789abcdef")).toBe(false);
  });

  it("leaves everything else to the app", () => {
    expect(at(false, "/", "/(authenticated)")).toBe(true);
    expect(at(false, "/_app/remote/abc/getStory")).toBe(true);
    expect(at(false, "/api/v4/entries")).toBe(true);
  });
});
