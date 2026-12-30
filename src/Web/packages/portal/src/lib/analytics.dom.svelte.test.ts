import { createRawSnippet, flushSync, mount, unmount } from "svelte";
import { expect, it, vi } from "vitest";
import { afterNavigate, type AfterNavigate } from "$app/navigation";
import { page } from "$app/state";
import { PLAUSIBLE_SCRIPT_SRC, setCounts, track } from "#lib/analytics.js";
import CountChoice from "#lib/components/CountChoice.svelte";
import SiteFooter from "#lib/components/SiteFooter.svelte";
import Layout from "../routes/+layout.svelte";

// Only a deployed site counts.
vi.mock("#lib/config.js", async (load) => ({
  ...(await load<typeof import("#lib/config.js")>()),
  PLAUSIBLE_DOMAIN: "docs.example.com",
}));

// It reads the list of the blog posts, which only the build has.
vi.mock("#lib/components/Seo.svelte", () => ({ default: () => {} }));

const scripts = () =>
  [...document.querySelectorAll("script")].filter(({ src }) => src === PLAUSIBLE_SCRIPT_SRC);
const choice = () => document.querySelector<HTMLElement>("[role=switch]")!;

/** Opens the page, up to the point where the router says that it is there. */
function load() {
  document.head.innerHTML = "";
  document.body.innerHTML = "";
  delete window.plausible;
  vi.mocked(afterNavigate).mockClear();
  const url = new URL("https://docs.example.com/docs");
  Object.assign(page, { url, params: {}, route: { id: "/docs" }, status: 200 });
  const children = createRawSnippet(() => ({ render: () => "<p>A page</p>" }));
  const shown = mount(Layout, { target: document.body, props: { children } });
  flushSync();
  for (const [arrived] of vi.mocked(afterNavigate).mock.calls) {
    arrived({ from: null, to: { url }, type: "enter" } as unknown as AfterNavigate);
  }
  return () => void unmount(shown);
}

it("loads the script one time, and keeps the first pageview until it runs", () => {
  setCounts(true);
  const leave = load();
  track("Outbound Click", { destination: "github" });
  expect(scripts()).toHaveLength(1);
  expect(scripts()[0].dataset.domain).toBe("docs.example.com");
  expect(window.plausible?.q).toMatchObject([
    ["pageview", {}],
    ["Outbound Click", {}],
  ]);
  leave();
});

it("has nothing of the count on a page that opens with the choice off", () => {
  setCounts(false);
  const leave = load();
  track("Outbound Click", { destination: "github" });
  const host = new URL(PLAUSIBLE_SCRIPT_SRC).host;
  expect(document.documentElement.outerHTML).not.toContain(host);
  expect(window.plausible).toBeUndefined();

  // Counting starts again without a reload.
  mount(CountChoice, { target: document.body });
  flushSync();
  choice().click();
  flushSync();
  track("Outbound Click", { destination: "github" });
  expect(scripts()).toHaveLength(1);
  expect(window.plausible?.q).toHaveLength(1);
  leave();
});

it("never shows the switch before it knows the choice", () => {
  setCounts(false);
  document.body.innerHTML = "";
  mount(CountChoice, { target: document.body });
  expect(choice().getAttribute("aria-checked")).toBe("false");
  expect(choice().closest(".invisible")).not.toBeNull();
  flushSync();
  expect(choice().getAttribute("aria-checked")).toBe("false");
  expect(choice().closest(".invisible")).toBeNull();
});

it("follows a choice that a person makes in another tab", () => {
  setCounts(true);
  document.body.innerHTML = "";
  mount(CountChoice, { target: document.body });
  flushSync();
  expect(choice().getAttribute("aria-checked")).toBe("true");
  setCounts(false);
  window.dispatchEvent(new StorageEvent("storage"));
  flushSync();
  expect(choice().getAttribute("aria-checked")).toBe("false");
});

it("is in the footer of each page, on a page of its own and not in the guide", () => {
  document.body.innerHTML = "";
  mount(SiteFooter, { target: document.body });
  const links = [...document.querySelectorAll("a")].map((link) => link.getAttribute("href"));
  expect(links).toContain("/privacy");
  expect(links.filter((link) => link?.includes("setup-guide"))).toEqual([]);
});

it("tells the script of Plausible about the choice at once, also from another tab", () => {
  setCounts(true);
  const leave = load();
  const { fetch } = window;
  const seen: [string, string | null, unknown][] = [];
  // Its reading time goes on until a pageview that it does not count.
  window.plausible = (event) =>
    void seen.push([event, localStorage.getItem("plausible_ignore"), window.fetch]);
  setCounts(false);
  expect(seen).toEqual([["pageview", "true", undefined]]);
  expect(window.fetch).toBe(fetch);
  window.dispatchEvent(new StorageEvent("storage", { key: "plausible_ignore" }));
  const told = seen.length;
  expect(told).toBeGreaterThan(1);
  setCounts(true);
  window.dispatchEvent(new StorageEvent("storage", { key: "plausible_ignore" }));
  expect(seen).toHaveLength(told);
  leave();
});
