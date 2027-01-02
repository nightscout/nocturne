import { Window } from "happy-dom";

const { DOMParser } = new Window();
/** @param {string} html */
const parse = (html) => new DOMParser().parseFromString(html, "text/html");

/** @param {{ textContent: string | null } | null | undefined} element */
const words = (element) => (element?.textContent ?? "").replace(/\s+/g, " ").trim();

/** @param {number} seconds */
const clock = (seconds) => `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;

/**
 * The videos that a docs page shows without a link to their own page.
 *
 * @param {string} html
 * @returns {string[]}
 */
export function videosWithNoLink(html) {
  if (!html.includes("<video")) return [];
  const document = parse(html);
  return [...document.querySelectorAll("video source")]
    .map((source) => source.getAttribute("src")?.match(/\/videos\/([^/]+)\.mp4$/)?.[1])
    .filter((id) => id !== undefined)
    .filter((id) => !document.querySelector(`a[href$="/docs/videos/${id}"]`));
}

/**
 * What is wrong with the built page of a docs video, for a reader and for a search engine: its
 * structured data must have what
 * https://developers.google.com/search/docs/appearance/structured-data/video asks for, and say what
 * the page shows.
 *
 * @typedef {{ name: string; start: number; end: number }} Chapter
 * @param {object} page
 * @param {string} page.url The page's address in the sitemap.
 * @param {string} page.html
 * @param {string} page.sitemap The whole sitemap.
 * @param {{ duration: number; chapters: Chapter[] }} page.video Its entry in the manifest of the
 *   films.
 * @param {(path: string) => boolean} page.inBuild Whether the build serves a path of the site.
 * @returns {string[]}
 */
export function watchPageProblems({ url, html, sitemap, video, inBuild }) {
  const document = parse(html);
  const json = document.querySelector('script[type="application/ld+json"]')?.textContent;
  /** @type {Record<string, any>[]} */
  const graph = json ? (JSON.parse(json)["@graph"] ?? []) : [];
  const described = graph.filter((thing) => thing["@type"] === "VideoObject");
  if (described.length !== 1) return [`${described.length} VideoObjects`];
  const [object] = described;

  /** @type {string[]} */
  const problems = [];
  /** @param {unknown} ok @param {string} problem */
  const need = (ok, problem) => {
    if (!ok) problems.push(problem);
  };
  /** @param {string} selector @param {string} name */
  const address = (selector, name) => {
    const given = document.querySelector(selector)?.getAttribute(name);
    return given ? new URL(given, url).href : undefined;
  };
  /** @param {unknown} file */
  const served = (file) =>
    typeof file === "string" &&
    file.startsWith(new URL("/", url).href) &&
    inBuild(new URL(file).pathname);
  const paragraphs = [...document.querySelectorAll("p")].map(words);

  need(
    object.name && words(document.querySelector("h1")) === object.name,
    "name is not the heading"
  );
  need(object.description && paragraphs.includes(object.description), "description is not shown");
  need(object.url === url, "url is not the page's");

  const [thumbnail] = object.thumbnailUrl ?? [];
  need(served(thumbnail), "no thumbnail in the build");
  need(/\.(?:jpe?g|png|webp)$/.test(thumbnail ?? ""), "the thumbnail is no JPEG, PNG or WebP");
  need(thumbnail === address("video", "poster"), "the poster is not the thumbnail");
  need(
    thumbnail === address('meta[property="og:image"]', "content"),
    "og:image is not the thumbnail"
  );
  need(served(object.contentUrl), "no video file in the build");
  need(object.contentUrl === address("video source", "src"), "contentUrl is not what plays");

  need(
    /T\d\d:\d\d:\d\d.*(?:Z|[+-]\d\d:\d\d)$/.test(object.uploadDate) &&
      !Number.isNaN(Date.parse(object.uploadDate)),
    "uploadDate is no time with a zone"
  );
  need(
    words(document.querySelector(`time[datetime="${object.uploadDate}"]`)),
    "uploadDate is not shown"
  );

  const [, minutes, seconds] = String(object.duration).match(/^PT(\d+)M(\d+)S$/) ?? [];
  const length = Number(minutes) * 60 + Number(seconds);
  need(length === Math.floor(video.duration), "duration is not the length of the film");
  need(
    paragraphs.some((text) => text.split(/[\s,.]+/).includes(clock(length))),
    "duration is not shown"
  );
  // Google takes the chapters of no shorter one.
  need(length >= 30, "shorter than 30 seconds");

  const clips = object.hasPart ?? [];
  need(clips.length > 0 && clips.length === video.chapters.length, "chapters are missing");
  let before = 0;
  for (const [index, clip] of clips.entries()) {
    const chapter = video.chapters[index];
    const at = `chapter ${index + 1}`;
    need(clip["@type"] === "Clip" && clip.name && clip.name === chapter?.name, `${at}: name`);
    need(
      Number.isInteger(clip.startOffset) &&
        clip.startOffset === chapter?.start &&
        clip.startOffset >= before &&
        clip.endOffset > clip.startOffset &&
        clip.endOffset <= length,
      `${at}: times`
    );
    need(clip.url === `${url}?t=${clip.startOffset}`, `${at}: url`);
    const link = document.querySelector(`a[href$="?t=${clip.startOffset}"]`);
    need(
      link && words(link) === `${clock(clip.startOffset)} ${clip.name}`,
      `${at}: is not in the list on the page`
    );
    before = clip.endOffset;
  }
  const names = new Set(clips.map((/** @type {Chapter} */ { name }) => name));
  need(names.size === clips.length, "two chapters have one name");

  const entry = sitemap.split("<url>").find((each) => each.includes(`<loc>${url}</loc>`)) ?? "";
  const listed = parse(entry);
  for (const [tag, value] of Object.entries({
    title: object.name,
    description: object.description,
    thumbnail_loc: thumbnail,
    content_loc: object.contentUrl,
    duration: String(length),
    publication_date: object.uploadDate,
  })) {
    const [inSitemap] = listed.getElementsByTagName(`video:${tag}`);
    need(words(inSitemap) === value, `the sitemap has another ${tag}`);
  }
  return problems;
}
