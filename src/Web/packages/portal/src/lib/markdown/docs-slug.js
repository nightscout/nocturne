/**
 * The page a file under content/docs is, as `utm_content` names it: the path the catch-all route
 * (routes/docs/[...slug]/+page.ts) serves it at, with the docs landing page as `overview`.
 *
 * @param {string} path
 */
export function docsSlug(path) {
  const rel = path.replace(/\.svx$/, "");
  if (rel === "index") return "overview";
  return rel.endsWith("/index") ? rel.slice(0, -"/index".length) : rel;
}
