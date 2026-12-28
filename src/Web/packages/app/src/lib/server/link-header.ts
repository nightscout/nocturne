const LINK_TAG = /<link\b[^>]*>/g;
const HREF = /\bhref="([^"]+)"/;

/**
 * The `Link` header for a page's HTML: the stylesheets and fonts its first paint waits for, which a
 * CDN can send as Early Hints while the server still renders. The modulepreloads stay in the head
 * only: they are not needed to paint, and some hundreds of them pass a proxy's header limit.
 */
export function earlyHintsLink(html: string, pageUrl: URL): string {
  const headEnd = html.indexOf("</head>");
  if (headEnd === -1) return "";
  const links: string[] = [];
  for (const [tag] of html.slice(0, headEnd).matchAll(LINK_TAG)) {
    const href = HREF.exec(tag)?.[1];
    if (href === undefined) continue;
    const path = new URL(href, pageUrl).pathname;
    // Kit marks a stylesheet it has inlined as disabled.
    if (tag.includes('rel="stylesheet"') && !/\bdisabled\b/.test(tag))
      links.push(`<${path}>; rel="preload"; as="style"`);
    else if (tag.includes('rel="preload"') && tag.includes('as="font"'))
      links.push(`<${path}>; rel="preload"; as="font"; type="font/woff2"; crossorigin`);
  }
  return links.join(", ");
}
