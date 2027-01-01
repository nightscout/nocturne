import type { BlogPostMeta } from "@nocturne/cms/blog/types";
import { videoFile, type Video } from "#lib/data/videos.js";
import { SITE_PAGES, canonicalUrl, postPage, sitePage } from "./pages.js";
import { WATCH_PAGES } from "./watch-pages.js";

function escapeXml(text: string): string {
  return text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");
}

/**
 * The video on a page, in the terms of
 * https://developers.google.com/search/docs/crawling-indexing/sitemaps/video-sitemaps.
 */
function videoXml(site: string, { watch, ...video }: Video): string {
  const tags = {
    thumbnail_loc: canonicalUrl(site, videoFile(video.poster)),
    title: watch.title,
    description: watch.description,
    content_loc: canonicalUrl(site, videoFile(video.video)),
    duration: String(Math.floor(video.duration)),
    publication_date: video.uploadDate,
  };
  const inner = Object.entries(tags).map(
    ([tag, text]) => `<video:${tag}>${escapeXml(text)}</video:${tag}>`
  );
  return `<video:video>${inner.join("")}</video:video>`;
}

/**
 * Only a blog post states when it changed (`lastmod`): the deploy builds from a checkout with no
 * history, so for any other page the only date to give is that of the build.
 */
export function sitemapXml(site: string, posts: BlogPostMeta[]): string {
  const pages = [
    ...SITE_PAGES.map((page) => sitePage(page.path, posts) ?? page),
    ...WATCH_PAGES,
    ...posts.map(postPage),
  ].filter(({ kind }) => kind !== "tool" && kind !== "unlisted");
  const urls = pages.map(({ path, date, video }) => {
    const lastmod = date ? `<lastmod>${escapeXml(date)}</lastmod>` : "";
    return `  <url><loc>${escapeXml(canonicalUrl(site, path))}</loc>${lastmod}${video ? videoXml(site, video) : ""}</url>`;
  });
  return [
    '<?xml version="1.0" encoding="UTF-8"?>',
    '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9" xmlns:video="http://www.google.com/schemas/sitemap-video/1.1">',
    ...urls,
    "</urlset>",
    "",
  ].join("\n");
}
