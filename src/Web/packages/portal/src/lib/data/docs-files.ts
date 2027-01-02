/** The path below `/docs` that a file of `src/content/docs` serves. */
export function docsFileSlug(file: string): string {
  const name = file.replace(/^.*\/content\/docs\//, "").replace(/\.svx$/, "");
  return name.endsWith("/index") ? name.slice(0, -"/index".length) : name;
}
