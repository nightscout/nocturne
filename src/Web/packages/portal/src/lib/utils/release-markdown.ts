import { Marked } from "marked";

const SAFE_PROTOCOLS = new Set(["http:", "https:", "mailto:"]);

function escapeHtml(text: string): string {
  return text
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function isSafeUrl(href: string): boolean {
  try {
    return SAFE_PROTOCOLS.has(new URL(href, "https://github.com/").protocol);
  } catch {
    return false;
  }
}

/**
 * An address as an attribute value. marked leaves an entity of the source in it, and a browser
 * reads entities in an attribute, so only `&amp;` counts as one and any other stays text.
 */
function escapeUrl(href: string): string {
  return escapeHtml(href.replace(/&amp;/g, "&"));
}

const titleAttribute = (title: string | null | undefined) =>
  title ? ` title="${escapeHtml(title)}"` : "";

/**
 * Release bodies come live from the GitHub API and quote contributors' PR titles. marked passes
 * HTML through untouched, so here raw HTML renders as text. A link or image to anything but http(s)
 * or mailto keeps only its text.
 */
const releaseMarked = new Marked({
  breaks: true,
  renderer: {
    html({ text }) {
      return escapeHtml(text);
    },
    link(token) {
      const text = this.parser.parseInline(token.tokens);
      if (!isSafeUrl(token.href)) return text;
      return `<a href="${escapeUrl(token.href)}"${titleAttribute(token.title)}>${text}</a>`;
    },
    image(token) {
      const alt = escapeHtml(token.text);
      if (!isSafeUrl(token.href)) return alt;
      return `<img src="${escapeUrl(token.href)}" alt="${alt}"${titleAttribute(token.title)}>`;
    },
  },
});

export function renderReleaseMarkdown(body: string | null): string {
  if (!body) return "";
  return releaseMarked.parse(body, { async: false });
}
