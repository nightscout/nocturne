import manifest from "virtual:blog-manifest";
import { SITE_URL } from "#lib/config.js";
import { sitemapXml } from "#lib/seo/sitemap.js";
import type { RequestHandler } from "./$types";

export const prerender = true;

export const GET: RequestHandler = () =>
  new Response(sitemapXml(SITE_URL, manifest.posts), {
    headers: { "Content-Type": "application/xml; charset=utf-8" },
  });
