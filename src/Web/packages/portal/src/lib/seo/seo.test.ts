import { existsSync, readdirSync, readFileSync } from "node:fs";
import { dirname, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import sharp from "sharp";
import { describe, expect, it } from "vitest";
import type { BlogPostMeta } from "@nocturne/cms/blog/types";
import { llmsTxt } from "#lib/llms.js";
import { SITE_PAGES, postPage, sitePage } from "./pages.js";
import { sitemapXml } from "./sitemap.js";
import { SOCIAL_CARDS, SOCIAL_IMAGE_SIZE, cardText, socialImage } from "./social-image.js";
import { pageGraph, structuredData } from "./structured-data.js";

const SITE = "https://getnocturne.dev";
const src = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
const portal = resolve(src, "..");

const post: BlogPostMeta = {
  title: "A post",
  slug: "a-post",
  date: "2026-12-01",
  tags: [],
  category: "",
  author: "",
  summary: "What the post says.",
};

function pathsUnder(dir: string, file: RegExp): string[] {
  return readdirSync(resolve(src, dir), { recursive: true, encoding: "utf8" })
    .map((name) => name.replaceAll("\\", "/"))
    .filter((name) => file.test(name))
    .map((name) => name.replace(file, "").replace(/\/$/, ""));
}

function graphOf(path: string) {
  const page = sitePage(path, []);
  if (!page) throw new Error(`No page at ${path}`);
  return pageGraph(SITE, page);
}

const thing = (path: string, type: string) =>
  graphOf(path).find((entry) => entry["@type"] === type);

describe("the pages of the site", () => {
  it("cover every route and every docs file", () => {
    const routes = pathsUnder("routes", /(?:^|\/)\+page\.svelte$/).filter(
      (route) => !route.includes("[")
    );
    const docs = pathsUnder("content/docs", /(?:(?:^|\/)index)?\.svx$/).map((slug) =>
      slug ? `docs/${slug}` : "docs"
    );
    const missing = [...routes, ...docs]
      .map((path) => `/${path}`)
      .filter((path) => !sitePage(path, []));
    expect(missing).toEqual([]);
  });

  it("have a path, a title and a description of their own", () => {
    for (const key of ["path", "title", "description"] as const) {
      const values = SITE_PAGES.map((page) => page[key]);
      expect(values.filter((value, index) => values.indexOf(value) !== index)).toEqual([]);
    }
  });

  it("have a description that a search result shows whole", () => {
    const wrong = SITE_PAGES.filter(
      ({ description }) => description.length < 150 || description.length > 160
    );
    expect(wrong.map(({ path, description }) => [path, description.length])).toEqual([]);
  });

  it("name the page, its section and the docs", () => {
    expect(sitePage("/docs/food/carbs", [])?.title).toBe(
      "Carb entries · Food & carbs · Nocturne docs"
    );
    expect(sitePage("/docs/food", [])?.title).toBe("Food & carbs · Nocturne docs");
  });

  it("include the blog posts, and nothing at another address", () => {
    expect(sitePage("/blog/a-post", [post])?.description).toBe(post.summary);
    expect(sitePage("/blog/another", [post])).toBeUndefined();
  });
});

describe("the sitemap", () => {
  const xml = sitemapXml(SITE, [post, { ...post, slug: "quiet", unlisted: true }]);

  it("lists the content pages and the listed posts", () => {
    expect(xml).toContain(`<loc>${SITE}/</loc>`);
    expect(xml).toContain(`<loc>${SITE}/docs/migrating-from-nightscout</loc>`);
    expect(xml).toContain(`<loc>${SITE}/blog/a-post</loc><lastmod>2026-12-01</lastmod>`);
  });

  it("leaves out the tools and the unlisted posts", () => {
    for (const path of ["/scalar", "/studio", "/blog/quiet"]) expect(xml).not.toContain(path);
  });

  it("leaves out the setup guide, and only what its switch hides links it", () => {
    const path = "/docs/setup-guide";
    expect(sitePage(path, [])?.kind).toBe("unlisted");
    expect(xml).not.toContain(path);
    expect(llmsTxt(SITE, [])).not.toContain(path);
    // The address, and not the folder of its components.
    const address = /docs\/setup-guide(?!\/)/;
    const linking = readdirSync(src, { recursive: true, encoding: "utf8" })
      .map((name) => name.replaceAll("\\", "/"))
      .filter(
        (name) => /\.(?:svelte|svx|ts)$/.test(name) && !/setup-guide\/|\.test\.ts$/.test(name)
      )
      .filter((name) => readFileSync(resolve(src, name), "utf8").match(address));
    expect(linking.sort()).toEqual([
      "lib/components/docs/SetupGuideLink.svelte",
      "lib/llms.ts",
      "lib/seo/pages.ts",
    ]);
  });

  it("has the blog only while a post is listed, and search skips the empty blog", () => {
    const index = `<loc>${SITE}/blog</loc>`;
    expect(xml).toContain(index);
    expect(sitePage("/blog", [post])?.kind).toBe("page");
    for (const posts of [[], [{ ...post, unlisted: true }]]) {
      expect(sitemapXml(SITE, posts)).not.toContain(index);
      expect(sitePage("/blog", posts)?.kind).toBe("unlisted");
    }
  });

  it("is the one that robots.txt names, and robots.txt turns no crawler away", () => {
    const robots = readFileSync(resolve(portal, "static/robots.txt"), "utf8");
    expect(robots).toContain(`Sitemap: ${SITE}/sitemap.xml`);
    expect(robots).not.toMatch(/^Disallow:\s*\S/m);
  });
});

describe("the structured data", () => {
  it("describes the application, the site and the organization on the home page", () => {
    expect(graphOf("/").map((entry) => entry["@type"])).toEqual([
      "Organization",
      "WebSite",
      "SoftwareApplication",
    ]);
    expect(thing("/", "SoftwareApplication")).toMatchObject({ offers: { price: "0" } });
  });

  it("describes a docs page as an article below its section", () => {
    expect(thing("/docs/food/carbs", "TechArticle")).toMatchObject({
      headline: "Carb entries",
      url: `${SITE}/docs/food/carbs`,
    });
    expect(thing("/docs/food/carbs", "BreadcrumbList")?.itemListElement).toEqual([
      { "@type": "ListItem", position: 1, name: "Nocturne docs", item: `${SITE}/docs` },
      { "@type": "ListItem", position: 2, name: "Food & carbs", item: `${SITE}/docs/food` },
      { "@type": "ListItem", position: 3, name: "Carb entries", item: `${SITE}/docs/food/carbs` },
    ]);
  });

  it("is one script element that no text in it can end early", () => {
    const page = sitePage("/docs", []);
    if (!page) throw new Error("No docs page");
    const hostile = { ...page, description: "</script><b>" };
    const [start, end] = ['<script type="application/ld+json">', "</script>"];

    const html = structuredData(SITE, hostile);

    expect(html.startsWith(start)).toBe(true);
    expect(html.indexOf("<", 1)).toBe(html.length - end.length);
    expect(html.endsWith(end)).toBe(true);
    expect(JSON.parse(html.slice(start.length, -end.length))).toEqual({
      "@context": "https://schema.org",
      "@graph": pageGraph(SITE, hostile),
    });
  });
});

describe("the social images", () => {
  const redraw = "run `pnpm --filter @nocturne/portal run social-images` and commit the result";

  it("show what each page is called now", () => {
    for (const page of SITE_PAGES) {
      expect(SOCIAL_CARDS[page.path], `${page.path}: ${redraw}`).toMatchObject(cardText(page));
    }
  });

  it("are in static/ at the size the pages give", async () => {
    for (const page of SITE_PAGES) {
      const file = resolve(portal, `static${socialImage(page).path}`);
      expect(existsSync(file), `${relative(portal, file)}: ${redraw}`).toBe(true);
      expect(await sharp(file).metadata()).toMatchObject(SOCIAL_IMAGE_SIZE);
    }
  });

  it("fall back to the blog's for a post without one, and to none over a post's own", () => {
    expect(socialImage(postPage(post)).path).toBe("/og/blog.png");
    expect(socialImage(postPage({ ...post, image: "/mine.png" }))).toEqual({ path: "/mine.png" });
  });
});
