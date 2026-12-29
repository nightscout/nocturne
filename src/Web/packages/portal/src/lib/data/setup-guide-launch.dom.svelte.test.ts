import { flushSync, mount, unmount, type Component } from "svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import DocsSidebar from "#lib/components/DocsSidebar.svelte";
import { guide } from "#lib/components/docs/setup-guide/guide.svelte.js";
import SetupGuide from "#lib/components/docs/setup-guide/SetupGuide.svelte";
import DocsPage from "../../routes/docs/+page.svelte";
import InstallationPage from "../../routes/docs/installation/+page.svelte";

const launch = vi.hoisted(() => ({ SETUP_GUIDE_LISTED: false }));
vi.mock("#lib/data/setup-guide-launch.js", () => launch);

const PATH = "/docs/setup-guide";
const SITE = "https://docs.example.com";
const robots = () => document.head.querySelector('meta[name="robots"]')?.getAttribute("content");

function at(hash: string) {
  Object.assign(page, { url: new URL(hash, `${SITE}${PATH}`) });
  flushSync();
}

function during(component: Component, check: () => void) {
  const shown = mount(component, { target: document.body });
  flushSync();
  check();
  void unmount(shown);
}

it("stays off until the beta", async () => {
  const actual = await vi.importActual("./setup-guide-launch.js");
  expect(actual).toMatchObject({ SETUP_GUIDE_LISTED: false });
});

describe.each([false, true])("with the switch at %s", (listed) => {
  beforeEach(() => {
    launch.SETUP_GUIDE_LISTED = listed;
    document.body.innerHTML = "";
    window.scrollTo = () => {};
    Element.prototype.animate = () => ({ cancel() {}, currentTime: 0 }) as unknown as Animation;
    guide.clear();
    at("");
  });

  it("the sitemap, the search engines and llms.txt follow it", async () => {
    // The list of pages reads the switch when it loads.
    vi.resetModules();
    const { sitePage } = await import("#lib/seo/pages.js");
    const { sitemapXml } = await import("#lib/seo/sitemap.js");
    const { llmsTxt } = await import("#lib/llms.js");
    expect(sitePage(PATH, [])?.kind).toBe(listed ? "page" : "unlisted");
    expect(sitemapXml(SITE, []).includes(`<loc>${SITE}${PATH}</loc>`)).toBe(listed);
    expect(llmsTxt(SITE, []).includes(`(${SITE}${PATH})`)).toBe(listed);
  });

  it("the docs follow it, and the pages say what the guide is", () => {
    const link = () => document.querySelector(`a[href="${PATH}"]`);
    during(DocsSidebar, () => expect(link() !== null).toBe(listed));
    for (const place of [DocsPage, InstallationPage]) {
      during(place, () => {
        expect(link() !== null).toBe(listed);
        expect(document.body.textContent.includes("get a plan with each step")).toBe(listed);
      });
    }
    during(InstallationPage, () => {
      const first = document.querySelector("a");
      expect(first === link()).toBe(listed);
    });
  });

  it("only the front page of the guide can be in search", () => {
    // While it is off, Seo.svelte marks the whole address.
    const marked = listed ? "noindex" : undefined;
    during(SetupGuide, () => {
      expect(robots()).toBeUndefined();
      at("#who");
      expect(robots()).toBe(marked);
      guide.answer("glucose", ["dexcom-g7"]);
      for (const hash of ["#map", "#print", "#device", ""]) {
        at(hash);
        expect(robots()).toBe(marked);
      }
    });
  });
});
