import { readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { reroute } from "./hooks";

const ROUTES = fileURLToPath(new URL("./routes", import.meta.url));
const isGroup = (name: string) => /^\(.+\)$/.test(name);

/** The first path segment of every route, route groups looked through, as SvelteKit matches them. */
function topLevelSegments(dir = ROUTES): string[] {
  return readdirSync(dir, { withFileTypes: true })
    .filter((entry) => entry.isDirectory())
    .flatMap((entry) =>
      isGroup(entry.name) ? topLevelSegments(join(dir, entry.name)) : [entry.name]
    );
}

const rerouted = (pathname: string) =>
  reroute({ url: new URL(`https://nocturne.test${pathname}`), fetch });

/**
 * `reroute` maps a path to the public route by its shape on every host, since it cannot rely on
 * seeing the forwarded host. That is safe only while no real route has a first segment of that
 * shape: a 16-character token literal, or a parameter that could hold one.
 */
describe("reroute", () => {
  const segments = topLevelSegments();

  it("finds the route tree", () => {
    expect(segments).toEqual(expect.arrayContaining(["settings", "wrapped", "wrapped-link"]));
  });

  it("leaves the path of every real route alone", () => {
    for (const segment of segments) {
      expect(rerouted(`/${segment}`), segment).toBeUndefined();
      expect(rerouted(`/${segment}/card.png`), segment).toBeUndefined();
    }
  });

  it("has no route whose first segment is a parameter a token could fill", () => {
    expect(segments.filter((segment) => segment.includes("["))).toEqual([]);
  });

  it("maps a token's path and its card", () => {
    expect(rerouted("/0123456789abcdef")).toBe("/wrapped-link/0123456789abcdef");
    expect(rerouted("/0123456789abcdef/card.png")).toBe("/wrapped-link/0123456789abcdef/card.png");
  });
});
