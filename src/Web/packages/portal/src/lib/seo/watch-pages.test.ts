import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { Window } from "happy-dom";
import sharp from "sharp";
import { describe, expect, it } from "vitest";
import { VIDEOS, clockTime, momentIn, type Video } from "#lib/data/videos.js";
import { videosWithNoLink, watchPageProblems } from "../../../scripts/watch-page-problems.mjs";
import { SITE_PAGES, type SitePage } from "./pages.js";
import { sitemapXml } from "./sitemap.js";
import { structuredData } from "./structured-data.js";
import { WATCH_PAGES, pagesWithVideo } from "./watch-pages.js";

const SITE = "https://getnocturne.dev";
const published = dirname(fileURLToPath(import.meta.resolve("@nocturne/video/manifest.json")));
const videos = Object.entries(VIDEOS);

describe("the published videos", () => {
  it("each have a page with a title and a description that no other page has", () => {
    expect(WATCH_PAGES.map(({ path }) => path)).toEqual(videos.map(([id]) => `/docs/videos/${id}`));
    for (const key of ["path", "title", "description"] as const) {
      const all = [...SITE_PAGES, ...WATCH_PAGES].map((page) => page[key]);
      expect(all.filter((value, index) => all.indexOf(value) !== index)).toEqual([]);
    }
  });

  it("have a description that a search result shows whole", () => {
    const wrong = WATCH_PAGES.filter(
      ({ description }) => description.length < 150 || description.length > 160
    );
    expect(wrong.map(({ path }) => path)).toEqual([]);
  });

  it.each(videos)("%s has chapters that follow each other inside the film", (_, video) => {
    expect(video.chapters.length).toBeGreaterThan(1);
    let before = 1;
    for (const { name, start, end } of video.chapters) {
      expect(name).not.toBe("");
      expect(start).toBeGreaterThanOrEqual(before);
      expect(end).toBeGreaterThan(start);
      before = end;
    }
    expect(before).toBeLessThan(video.duration);
  });

  it.each(videos)("%s has a thumbnail that is a moment of a chapter", async (_, video) => {
    const { chapters, thumbnailAt } = video;
    // The title card is before the first chapter and the logo after the last.
    expect(thumbnailAt).toBeGreaterThan(chapters[0].start);
    expect(thumbnailAt).toBeLessThan(chapters[chapters.length - 1].end);

    const image = sharp(resolve(published, video.poster));
    const { width, height, format } = await image.metadata();
    expect({ width, height, format }).toEqual({ width: 1280, height: 720, format: "webp" });
    // A note shows below the app in a chapter, and never on the title card or a blank frame.
    const notes = image.extract({ left: 0, top: 570, width: 1100, height: 110 }).greyscale();
    // `stats()` reads the input, not what was cut from it.
    const { channels } = await sharp(await notes.png().toBuffer()).stats();
    expect(channels[0].max).toBeGreaterThan(200);
  });

  it("are below the docs page that shows them", () => {
    expect(pagesWithVideo("agp")).toEqual([
      { title: "Glucose profile (AGP)", slug: "reports/agp" },
    ]);
    expect(pagesWithVideo("overview")).toEqual([{ title: "Reports", slug: "reports" }]);
    const unused = WATCH_PAGES.filter(({ section }) => !section).map(({ path }) => path);
    expect(unused, 'no docs page shows it with <Video id="..." />').toEqual([]);
  });
});

describe("the moment in an address", () => {
  it.each([
    ["?t=27", 27],
    ["?t=0", 0],
    ["?utm_source=x&t=5.5", 5.5],
    ["", undefined],
    ["?t=", undefined],
    ["?t=abc", undefined],
    ["?t=-1", undefined],
    ["?t=75", undefined],
  ])("%s is %s", (search, moment) => {
    expect(momentIn(search, 75)).toBe(moment);
  });
});

const { DOMParser } = new Window();
type Document = ReturnType<InstanceType<typeof DOMParser>["parseFromString"]>;

/** The structured data of a video, as a test changes it. */
type VideoData = {
  "@type": string;
  name?: string;
  description?: string;
  thumbnailUrl?: string[];
  uploadDate: string;
  duration: string;
  contentUrl: string;
  hasPart: { name: string; startOffset: number; url: string }[];
};

function element(document: Document, selector: string) {
  const found = document.querySelector(selector);
  if (!found) throw new Error(`No ${selector} on the page`);
  return found;
}

/** A page as the site builds it, cut down to what the check reads. */
function built(page: SitePage, video: Video) {
  const chapters = video.chapters.map(
    ({ name, start }) => `<a class="x" href="../../docs/videos/agp?t=${start}"><span>
      ${clockTime(start)}</span> <span>${name}</span></a>`
  );
  return {
    url: `${SITE}${page.path}`,
    video,
    sitemap: sitemapXml(SITE, []),
    inBuild: (path: string) => ["/videos/agp.mp4", "/videos/agp.webp"].includes(path),
    html: `<head><meta property="og:image" content="${SITE}/videos/agp.webp"/>
      ${structuredData(SITE, page)}</head>
      <h1>${page.heading}</h1>
      <video controls="" poster="../../videos/agp.webp"><source src="../../videos/agp.mp4"/></video>
      <p>${page.description}</p>
      <p>Length ${clockTime(video.duration)}. <time datetime="${video.uploadDate}">x</time></p>
      ${chapters.join("")}`,
  };
}

describe("the check of the built page", () => {
  const page = WATCH_PAGES[0];
  const video = videos[0][1];
  const good = built(page, video);
  const problems = (change: Partial<typeof good>) => watchPageProblems({ ...good, ...change });
  /** The problems of the good page once `change` was made to it, or to the VideoObject in it. */
  const changed = (change: (document: Document, object: VideoData) => void) => {
    const document = new DOMParser().parseFromString(good.html, "text/html");
    const script = element(document, "script");
    const data: { "@graph": VideoData[] } = JSON.parse(script.textContent);
    change(document, data["@graph"][1]);
    script.textContent = JSON.stringify(data);
    const html = document.documentElement.outerHTML;
    return { html, problems: problems({ html }) };
  };

  it("finds nothing wrong with a good page", () => {
    expect(problems({})).toEqual([]);
  });

  it("finds nothing wrong with a page that was parsed and not changed", () => {
    expect(changed(() => {}).problems).toEqual([]);
  });

  it("asks for a VideoObject", () => {
    expect(changed((_, object) => (object["@type"] = "Article")).problems).toEqual([
      "0 VideoObjects",
    ]);
    expect(changed((document) => element(document, "script").remove()).problems).toEqual([
      "0 VideoObjects",
    ]);
  });

  it.each<[string, (document: Document, object: VideoData) => void, string]>([
    ["name", (_, object) => delete object.name, "name is not the heading"],
    ["description", (_, object) => delete object.description, "description is not shown"],
    ["thumbnail", (_, object) => delete object.thumbnailUrl, "no thumbnail in the build"],
    [
      "time zone",
      (_, object) => (object.uploadDate = "2026-10-24T17:59:33"),
      "uploadDate is no time with a zone",
    ],
    [
      "duration",
      (_, object) => (object.duration = "PT74S"),
      "duration is not the length of the film",
    ],
    ["video file", (_, object) => (object.contentUrl = "x"), "no video file in the build"],
    ["chapters", (_, object) => (object.hasPart = []), "chapters are missing"],
    ["clip name", (_, { hasPart }) => (hasPart[0].name = ""), "chapter 1: name"],
    ["clip time", (_, { hasPart }) => (hasPart[1].startOffset = 26), "chapter 2: times"],
    ["clip address", (_, { hasPart }) => (hasPart[1].url = `${good.url}#27`), "chapter 2: url"],
    [
      "link of a chapter",
      (document) => element(document, 'a[href$="?t=27"]').removeAttribute("href"),
      "chapter 2: is not in the list on the page",
    ],
    ["heading", (document) => element(document, "h1").remove(), "name is not the heading"],
    [
      "poster",
      (document) => element(document, "video").removeAttribute("poster"),
      "the poster is not the thumbnail",
    ],
    [
      "preview image",
      (document) => element(document, "meta").setAttribute("content", "x"),
      "og:image is not the thumbnail",
    ],
    ["player", (document) => element(document, "source").remove(), "contentUrl is not what plays"],
  ])("finds a page without its %s", (_, change, problem) => {
    const { html, problems: found } = changed(change);
    expect(html).not.toBe(changed(() => {}).html);
    expect(found).toContain(problem);
  });

  it("finds a file that the build lacks, a short film and another sitemap entry", () => {
    expect(problems({ inBuild: () => false })).toEqual([
      "no thumbnail in the build",
      "no video file in the build",
    ]);
    expect(
      problems(built({ ...page, video: { ...video, duration: 20 } }, { ...video, duration: 20 }))
    ).toContain("shorter than 30 seconds");
    expect(problems({ sitemap: good.sitemap.replaceAll("agp.webp", "other.webp") })).toEqual([
      "the sitemap has another thumbnail_loc",
    ]);
  });

  it("finds a video that a docs page shows without a link to its page", () => {
    const shown = '<video><source src="../../videos/agp.mp4"></video>';
    expect(videosWithNoLink(shown)).toEqual(["agp"]);
    expect(videosWithNoLink(`${shown}<a href="../docs/videos/agp">x</a>`)).toEqual([]);
    expect(videosWithNoLink("<p>No video</p>")).toEqual([]);
  });
});
