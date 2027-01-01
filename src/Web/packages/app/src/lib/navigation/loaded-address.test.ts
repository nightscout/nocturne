import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import { navigation } from "#lib/test-stubs/navigating.svelte.js";
import { SHOWN_ADDRESS_HEADER } from "./sign-in-address";
import { addressShownFor, createShownAddressFetch } from "./loaded-address";

const ORIGIN = "https://nocturne.test";
const OLD = `${ORIGIN}/settings/account?linked=success`;
const at = (href: string) => new URL(href, ORIGIN);
const show = (href: string) => vi.stubGlobal("window", { location: at(href) });

beforeEach(() => {
  page.url = at(OLD);
  show("/settings/account?tab=security");
});

afterEach(() => {
  page.url = new URL("http://localhost");
  Object.assign(navigation, { to: null, type: null });
  vi.unstubAllGlobals();
});

describe("addressShownFor", () => {
  it("is the shown address for a reload of the page on screen", () => {
    expect(addressShownFor(at(OLD))).toBe("/settings/account?tab=security");
  });

  it("is the page's own address where nothing changed it", () => {
    show(OLD);
    expect(addressShownFor(at(OLD))).toBe("/settings/account?linked=success");
  });

  it.each(["/reports?days=7", "/settings/account", "/settings/account?linked=already"])(
    "is the target %s of a navigation or of a load ahead of a click",
    (target) => {
      expect(addressShownFor(at(target))).toBe(target);
      Object.assign(navigation, { to: { url: at(target) }, type: "link" });
      expect(addressShownFor(at(target))).toBe(target);
    }
  );

  it("is the target of a navigation to the address that the page on screen came from", () => {
    Object.assign(navigation, { to: { url: at(OLD) }, type: "goto" });

    expect(addressShownFor(at(OLD))).toBe("/settings/account?linked=success");
  });

  it("is what Back shows, not the address that the entry loads from", () => {
    page.url = at("/reports");
    show("/settings/account");
    Object.assign(navigation, { to: { url: at("/settings/account") }, type: "popstate" });

    expect(addressShownFor(at(OLD))).toBe("/settings/account");
  });
});

describe("createShownAddressFetch", () => {
  const sent = async (input: string | URL, init?: RequestInit) => {
    const original = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      Response.json({})
    );
    await createShownAddressFetch(original)(input, init);
    expect(original).toHaveBeenCalledOnce();
    expect(original.mock.calls[0]![0]).toBe(input);
    return new Headers(original.mock.calls[0]![1]?.headers);
  };
  const DATA = `${ORIGIN}/settings/account/__data.json?linked=success&x-sveltekit-invalidated=11`;

  it("names the shown address in a request for the data of the page on screen", async () => {
    const headers = await sent(DATA, { headers: { accept: "application/json" } });

    expect(headers.get(SHOWN_ADDRESS_HEADER)).toBe("/settings/account?tab=security");
    expect(headers.get("accept")).toBe("application/json");
  });

  it("knows the page by its query, however that is encoded", async () => {
    page.url = at("/reports?q=a%20b");
    show("/reports");

    const headers = await sent(`${ORIGIN}/reports/__data.json?q=a+b&x-sveltekit-invalidated=1`);
    expect(headers.get(SHOWN_ADDRESS_HEADER)).toBe("/reports");
  });

  it("names it for the front page", async () => {
    page.url = at("/?welcome=1");
    show("/");

    const headers = await sent(`${ORIGIN}/__data.json?welcome=1&x-sveltekit-invalidated=1`);
    expect(headers.get(SHOWN_ADDRESS_HEADER)).toBe("/");
  });

  it.each([
    ["the data of another page", `${ORIGIN}/reports/__data.json?x-sveltekit-invalidated=1`],
    ["a call to the API", `${ORIGIN}/api/v4/status?linked=success`],
    ["another origin", "https://elsewhere.test/settings/account/__data.json?linked=success"],
  ])("adds nothing to a request for %s", async (_what, url) => {
    expect((await sent(url)).has(SHOWN_ADDRESS_HEADER)).toBe(false);
  });

  it("adds nothing where the address is the page's own", async () => {
    show(OLD);
    expect((await sent(DATA)).has(SHOWN_ADDRESS_HEADER)).toBe(false);
  });
});
