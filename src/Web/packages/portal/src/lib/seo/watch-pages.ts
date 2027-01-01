/**
 * The page of each docs video. It reads every docs file to find those that show a video, so only
 * what runs at build time imports it: the page gets its entry from its `load`.
 */
import { docsFileSlug } from "#lib/data/docs-files.js";
import { VIDEOS, videoFile, watchPath } from "#lib/data/videos.js";
import { sitePage, type SitePage } from "./pages.js";

const DOCS = import.meta.glob<string>("../../content/docs/**/*.svx", {
  query: "?raw",
  import: "default",
  eager: true,
});

/** The docs pages that show a video. */
export function pagesWithVideo(id: string): { title: string; slug: string }[] {
  return Object.entries(DOCS)
    .filter(([, text]) => text.includes(`<Video id="${id}"`))
    .map(([file]) => docsFileSlug(file))
    .flatMap((slug) => {
      const page = sitePage(`/docs/${slug}`, []);
      return page ? { title: page.heading, slug } : [];
    });
}

/** The page that a breadcrumb puts the video below. */
function sectionOf(id: string): SitePage["section"] {
  const page = pagesWithVideo(id).at(0);
  return page && { title: page.title, path: `/docs/${page.slug}` };
}

export const WATCH_PAGES: SitePage[] = Object.entries(VIDEOS).map(([id, video]) => ({
  path: watchPath(id),
  heading: video.watch.title,
  title: `${video.watch.title} · Nocturne video`,
  description: video.watch.description,
  section: sectionOf(id),
  kind: "video",
  image: videoFile(video.poster),
  video,
}));
