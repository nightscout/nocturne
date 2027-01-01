/**
 * The schema.org descriptions (JSON-LD) of the home page, the docs pages and the pages of the
 * videos.
 */
import { LINKS } from "#lib/data/links.js";
import { momentQuery, videoFile, type Video } from "#lib/data/videos.js";
import { canonicalUrl, type SitePage } from "./pages.js";

type Thing = { "@type": string; [property: string]: unknown };

const DOCS_ROOT = { title: "Nocturne docs", path: "/docs" };

function homeGraph(site: string, page: SitePage): Thing[] {
  const url = canonicalUrl(site, page.path);
  const publisher = { "@id": `${url}#organization` };
  return [
    {
      "@type": "Organization",
      "@id": publisher["@id"],
      name: "Nightscout Foundation",
      url: LINKS.foundation,
    },
    { "@type": "WebSite", "@id": `${url}#website`, name: "Nocturne", url, publisher },
    {
      "@type": "SoftwareApplication",
      "@id": `${url}#software`,
      name: "Nocturne",
      description: page.description,
      url,
      applicationCategory: "HealthApplication",
      operatingSystem: "Linux, Windows, macOS",
      softwareRequirements: "Docker",
      sameAs: LINKS.github,
      offers: { "@type": "Offer", price: "0", priceCurrency: "USD" },
      publisher,
    },
  ];
}

function breadcrumbs(site: string, trail: { title: string; path: string }[]): Thing {
  return {
    "@type": "BreadcrumbList",
    itemListElement: trail.map(({ title, path }, index) => ({
      "@type": "ListItem",
      position: index + 1,
      name: title,
      item: canonicalUrl(site, path),
    })),
  };
}

/** From the docs to the page. */
function docsTrail(page: SitePage): { title: string; path: string }[] {
  return [
    DOCS_ROOT,
    // Search engines reject a crumb without an address, so a section with no overview is left out.
    ...(page.section?.path ? [{ title: page.section.title, path: page.section.path }] : []),
    ...(page.path === DOCS_ROOT.path ? [] : [{ title: page.heading, path: page.path }]),
  ];
}

/**
 * A length as ISO 8601 writes it, in the whole seconds that `clockTime()` shows: 75.9 are
 * `PT1M15S`.
 */
function isoDuration(seconds: number): string {
  const whole = Math.floor(seconds);
  return `PT${Math.floor(whole / 60)}M${whole % 60}S`;
}

/**
 * What https://developers.google.com/search/docs/appearance/structured-data/video asks of the page
 * of a video.
 */
function videoGraph(site: string, page: SitePage, video: Video): Thing[] {
  const url = canonicalUrl(site, page.path);
  return [
    breadcrumbs(site, docsTrail(page)),
    {
      "@type": "VideoObject",
      name: page.heading,
      description: page.description,
      thumbnailUrl: [canonicalUrl(site, videoFile(video.poster))],
      uploadDate: video.uploadDate,
      duration: isoDuration(video.duration),
      contentUrl: canonicalUrl(site, videoFile(video.video)),
      url,
      inLanguage: "en",
      hasPart: video.chapters.map(({ name, start, end }) => ({
        "@type": "Clip",
        name,
        startOffset: start,
        endOffset: end,
        url: url + momentQuery(start),
      })),
    },
  ];
}

function docsGraph(site: string, page: SitePage): Thing[] {
  const url = canonicalUrl(site, page.path);
  const trail = docsTrail(page);
  return [
    ...(trail.length > 1 ? [breadcrumbs(site, trail)] : []),
    {
      "@type": "TechArticle",
      headline: page.heading,
      description: page.description,
      url,
      mainEntityOfPage: url,
      inLanguage: "en",
      isPartOf: { "@type": "WebSite", name: "Nocturne", url: canonicalUrl(site, "/") },
    },
  ];
}

/** What a page says of itself in schema.org terms; empty where it says nothing. */
export function pageGraph(site: string, page: SitePage): Thing[] {
  if (page.kind === "home") return homeGraph(site, page);
  if (page.video) return videoGraph(site, page, page.video);
  return page.kind === "docs" ? docsGraph(site, page) : [];
}

/** The JSON-LD script element of a page, or an empty string where the page has none. */
export function structuredData(site: string, page: SitePage): string {
  const graph = pageGraph(site, page);
  if (graph.length === 0) return "";
  // A `<` in a text could close the script element.
  const json = JSON.stringify({ "@context": "https://schema.org", "@graph": graph }).replaceAll(
    "<",
    "\\u003c"
  );
  return `<script type="application/ld+json">${json}</script>`;
}
