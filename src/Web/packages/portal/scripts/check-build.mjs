// Fails the deploy when the prerendered site has no copy: a build whose
// translations compile to empty strings still succeeds and prerenders blank
// headings. It also fails when a page in the sitemap was not built, or its head lacks what search
// engines and link previews read, or when a docs video has no page that they can read it on. Run after `pnpm run build`, before uploading the artifact. Pass a
// build directory as the first argument (defaults to `build`).

import { readFileSync, readdirSync, existsSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { videosWithNoLink, watchPageProblems } from "./watch-page-problems.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const buildDir = resolve(process.argv[2] ?? resolve(here, "../build"));

const PAGES = ["index.html", "get-involved.html", "features.html", "faq.html", "docs.html"];
const MIN_VISIBLE_CHARS = 400;

/** SvelteKit may emit `features.html` or `features/index.html`; take whichever exists. */
function pagePath(page) {
  const flat = resolve(buildDir, page);
  if (existsSync(flat)) return flat;
  const nested = resolve(buildDir, page.replace(/\.html$/, ""), "index.html");
  if (existsSync(nested)) return nested;
  return null;
}

/**
 * Quoted attribute values may contain `>` (e.g. `has-[>svg]:px-3`), so a tag ends at the first
 * unquoted `>`. A removed part leaves a space, here and in `visibleText`, so that the text on its
 * two sides cannot join into a new tag.
 */
function stripTags(html) {
  // eslint-disable-next-line security/detect-unsafe-regex -- linear: the alternatives start with disjoint characters (non-quote, ", ')
  return html.replace(/<(?:[^>"']|"[^"]*"|'[^']*')*>/g, " ");
}

function visibleText(html) {
  const withoutScripts = html
    .replace(/<script\b[^>]*>[\s\S]*?<\/script\b[^>]*>/gi, " ")
    .replace(/<style\b[^>]*>[\s\S]*?<\/style\b[^>]*>/gi, " ")
    .replace(/<!--[\s\S]*?-->/g, " ");
  return stripTags(withoutScripts).replace(/\s+/g, " ").trim();
}

/** Returns the visible-text length on success, or a `{ reason }` on failure. */
function checkPage(html) {
  const text = visibleText(html);
  if (text.length < MIN_VISIBLE_CHARS) {
    return { reason: `only ${text.length} chars of visible text (need ${MIN_VISIBLE_CHARS})` };
  }

  const h1 = html.match(/<h1\b[^>]*>([\s\S]*?)<\/h1>/i);
  if (!h1) return { reason: "no <h1> element" };
  if (!stripTags(h1[1]).replace(/\s+/g, " ").trim()) return { reason: "empty <h1>" };

  return { chars: text.length };
}

let failed = false;

for (const page of PAGES) {
  const path = pagePath(page);
  if (!path) {
    console.log(`FAIL ${page}  not found in ${buildDir}`);
    failed = true;
    continue;
  }

  const result = checkPage(readFileSync(path, "utf8"));
  if (result.reason) {
    console.log(`FAIL ${page}  ${result.reason}`);
    failed = true;
  } else {
    console.log(`ok   ${page}  ${result.chars} chars`);
  }
}

/** The value of the first match of `pattern` in the page's head. */
function inHead(html, pattern) {
  return html.slice(0, html.indexOf("</head>")).match(pattern)?.[1];
}

/** What is wrong with the head of the page at `url`, or an empty list. */
function headProblems(url, html, titles) {
  const problems = [];
  const title = inHead(html, /<title>([^<]+)<\/title>/);
  if (!title) problems.push("no title");
  else if (titles.has(title)) problems.push(`the title of ${titles.get(title)}`);
  titles.set(title, url);
  if ((html.match(/<title>/g) ?? []).length > 1) problems.push("two titles");

  if (inHead(html, /<link rel="canonical" href="([^"]+)"/) !== url) problems.push("canonical");
  if (inHead(html, /<meta property="og:url" content="([^"]+)"/) !== url) problems.push("og:url");
  if (!inHead(html, /<meta name="description" content="([^"]+)"/)) problems.push("description");
  if (!inHead(html, /<meta name="twitter:card" content="([^"]+)"/)) problems.push("twitter:card");
  if (inHead(html, /<meta name="robots" content="([^"]+)"/)) problems.push("robots");

  const image = inHead(html, /<meta property="og:image" content="([^"]+)"/);
  const isOwnImage = image?.startsWith(new URL("/", url).href);
  if (!image) problems.push("no og:image");
  else if (isOwnImage && !existsSync(resolve(buildDir, new URL(image).pathname.slice(1)))) {
    problems.push(`og:image ${image} is not in the build`);
  }

  const data = inHead(html, /<script type="application\/ld\+json">([\s\S]*?)<\/script>/);
  const { pathname } = new URL(url);
  const needsData = pathname === "/" || pathname === "/docs" || pathname.startsWith("/docs/");
  if (needsData && !data) problems.push("no JSON-LD");
  if (data) JSON.parse(data);
  return problems;
}

const sitemap = resolve(buildDir, "sitemap.xml");
const urls = existsSync(sitemap)
  ? [...readFileSync(sitemap, "utf8").matchAll(/<loc>([^<]+)<\/loc>/g)].map(([, url]) => url)
  : [];
const titles = new Map();
let badPages = 0;

for (const url of urls) {
  const path = pagePath(`${new URL(url).pathname.slice(1) || "index"}.html`);
  const problems = path ? headProblems(url, readFileSync(path, "utf8"), titles) : ["not built"];
  if (problems.length === 0) continue;
  console.log(`FAIL ${url}  ${problems.join(", ")}`);
  badPages++;
}
if (urls.length === 0) console.log("FAIL sitemap.xml  missing or empty");
else if (badPages === 0) console.log(`ok   sitemap.xml  ${urls.length} pages`);
if (urls.length === 0 || badPages > 0) failed = true;

const videos = JSON.parse(
  readFileSync(fileURLToPath(import.meta.resolve("@nocturne/video/manifest.json")), "utf8")
);
const inBuild = (path) => existsSync(resolve(buildDir, path.slice(1)));
let badVideos = 0;
for (const [id, video] of Object.entries(videos)) {
  const url = urls.find((each) => new URL(each).pathname === `/docs/videos/${id}`);
  const path = pagePath(`docs/videos/${id}.html`);
  const problems =
    url && path
      ? watchPageProblems({
          url,
          video,
          html: readFileSync(path, "utf8"),
          sitemap: readFileSync(sitemap, "utf8"),
          inBuild,
        })
      : ["no page in the build and the sitemap"];
  if (problems.length === 0) continue;
  console.log(`FAIL video ${id}  ${problems.join(", ")}`);
  badVideos++;
}
for (const name of readdirSync(resolve(buildDir, "docs"), { recursive: true, encoding: "utf8" })) {
  if (!name.endsWith(".html")) continue;
  const unlinked = videosWithNoLink(readFileSync(resolve(buildDir, "docs", name), "utf8"));
  for (const id of unlinked.filter(
    (each) => resolve("/", name) !== resolve("/videos", `${each}.html`)
  )) {
    console.log(`FAIL docs/${name}  shows the video ${id} with no link to its page`);
    badVideos++;
  }
}
if (badVideos === 0) console.log(`ok   videos  ${Object.keys(videos).length} pages`);
else failed = true;

if (!existsSync(resolve(buildDir, "robots.txt"))) {
  console.log("FAIL robots.txt  not found");
  failed = true;
}
const notFound = pagePath("404.html");
if (
  !notFound ||
  !readFileSync(notFound, "utf8").includes('<meta name="robots" content="noindex"')
) {
  console.log("FAIL 404.html  not found, or not marked noindex");
  failed = true;
}

process.exit(failed ? 1 : 0);
