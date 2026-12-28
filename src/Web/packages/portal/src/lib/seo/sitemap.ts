import { listedPosts } from "@nocturne/cms/blog/manifest";
import type { BlogPostMeta } from "@nocturne/cms/blog/types";
import { SITE_PAGES, canonicalUrl, postPage, type SitePage } from "./pages.js";

function escapeXml(text: string): string {
  return text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");
}

/**
 * Only a blog post states when it changed (`lastmod`): the deploy builds from a checkout with no
 * history, so for any other page the only date to give is that of the build.
 */
export function sitemapXml(site: string, posts: BlogPostMeta[]): string {
  const pages: SitePage[] = [
    ...SITE_PAGES.filter(({ kind }) => kind !== "tool" && kind !== "unlisted"),
    ...listedPosts(posts).map(postPage),
  ];
  const urls = pages.map(({ path, date }) => {
    const lastmod = date ? `<lastmod>${escapeXml(date)}</lastmod>` : "";
    return `  <url><loc>${escapeXml(canonicalUrl(site, path))}</loc>${lastmod}</url>`;
  });
  return [
    '<?xml version="1.0" encoding="UTF-8"?>',
    '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">',
    ...urls,
    "</urlset>",
    "",
  ].join("\n");
}
