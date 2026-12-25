import { readdirSync } from "node:fs";

/** `<document>/tag/<page>`, the id Scalar gives the section of a page in the API reference. */
const PAGE_ANCHOR = /^([^/]+)\/tag\/([^/]+)$/;

/**
 * Whether the API reference at /scalar has a page with this id. Scalar renders the reference in the
 * browser, so the prerendered page holds none of its ids and SvelteKit reports every link to one as
 * missing. The pages are the markdown files under docs/api-descriptions (its README has the
 * convention), whose names Scalar lowercases in the id.
 *
 * @param {string} id
 * @param {string} descriptionsDir
 */
export function isReferenceAnchor(id, descriptionsDir) {
  const [, document, page] = PAGE_ANCHOR.exec(id) ?? [];
  if (!document || !page || page.startsWith("_")) return false;

  // eslint-disable-next-line security/detect-non-literal-fs-filename -- the directory vite.config.ts names, not request input
  return readdirSync(descriptionsDir, { recursive: true, encoding: "utf8" }).some((file) => {
    const segments = file.split(/[\\/]/);
    return (
      segments.length > 1 &&
      segments[0] === document &&
      segments.at(-1)?.toLowerCase() === `${page}.md`
    );
  });
}
