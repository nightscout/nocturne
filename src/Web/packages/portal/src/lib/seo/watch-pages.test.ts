import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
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
  const withHtml = (from: string | RegExp, to: string) => {
    const html = good.html.replace(from, to);
    expect(html).not.toBe(good.html);
    return problems({ html });
  };

  it("finds nothing wrong with a good page", () => {
    expect(problems({})).toEqual([]);
  });

  it("asks for a VideoObject", () => {
    expect(withHtml("VideoObject", "Article")).toEqual(["0 VideoObjects"]);
    expect(withHtml(structuredData(SITE, page), "")).toEqual(["0 VideoObjects"]);
  });

  it.each([
    ["name", /"name":"How to read[^"]*","description"/, '"description"', "name is not the heading"],
    ["description", /"description":"[^"]*",/, "", "description is not shown"],
    ["thumbnail", /"thumbnailUrl":\[[^\]]*\],/, "", "no thumbnail in the build"],
    ["time zone", /("uploadDate":"[^"]*)Z"/, '$1"', "uploadDate is no time with a zone"],
    [
      "duration",
      '"duration":"PT1M14S"',
      '"duration":"PT74S"',
      "duration is not the length of the film",
    ],
    ["video file", /"contentUrl":"[^"]*"/, '"contentUrl":"x"', "no video file in the build"],
    ["chapters", /"hasPart":\[.*\]\}\]/, '"hasPart":[]}]', "chapters are missing"],
    ["clip name", /("Clip","name":")[^"]*/, "$1", "chapter 1: name"],
    ["clip time", '"startOffset":27', '"startOffset":26', "chapter 2: times"],
    ["clip address", "agp?t=27", "agp#27", "chapter 2: url"],
    [
      "link of a chapter",
      '../../docs/videos/agp?t=27"',
      '"',
      "chapter 2: is not in the list on the page",
    ],
    ["heading", /<h1>.*<\/h1>/, "<h1></h1>", "name is not the heading"],
    ["poster", 'poster="../../videos/agp.webp"', "", "the poster is not the thumbnail"],
    ["preview image", /content="[^"]*agp.webp"/, 'content="x"', "og:image is not the thumbnail"],
    ["player", /<source[^>]*>/, "", "contentUrl is not what plays"],
  ])("finds a page without its %s", (_, from, to, problem) => {
    expect(withHtml(from, to)).toContain(problem);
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
