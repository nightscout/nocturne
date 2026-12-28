/** The schema.org descriptions (JSON-LD) of the home page and the docs pages. */
import { LINKS } from "#lib/data/links.js";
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

function docsGraph(site: string, page: SitePage): Thing[] {
  const url = canonicalUrl(site, page.path);
  const trail = [
    DOCS_ROOT,
    // Search engines reject a crumb without an address, so a section with no overview is left out.
    ...(page.section?.path ? [{ title: page.section.title, path: page.section.path }] : []),
    ...(page.path === DOCS_ROOT.path ? [] : [{ title: page.heading, path: page.path }]),
  ];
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

/** The JSON-LD script element of a page, or an empty string where the page has none. */
export function structuredData(site: string, page: SitePage): string {
  const graph =
    page.kind === "home"
      ? homeGraph(site, page)
      : page.kind === "docs"
        ? docsGraph(site, page)
        : [];
  if (graph.length === 0) return "";
  // A `<` in a text could close the script element.
  const json = JSON.stringify({ "@context": "https://schema.org", "@graph": graph }).replaceAll(
    "<",
    "\\u003c"
  );
  return `<script type="application/ld+json">${json}</script>`;
}
