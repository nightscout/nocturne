import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { svelteElements } from "#lib/test-utils/source-parse.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

/**
 * A menu's own `max-h-*` replaces the shared limit to the room in the window, so it has to hold
 * that limit itself: without it, the last items of a menu in a low window cannot be reached.
 */
const MENUS = {
  "DropdownMenu.Content": "dropdown-menu",
  "DropdownMenu.SubContent": "menu",
  "ContextMenu.Content": "context-menu",
  "ContextMenu.SubContent": "menu",
  "Select.Content": "select",
};

/** Every height a menu sets, and whether it holds the limit bits-ui gives that kind of menu. */
function heightsOf(source: string): { height: string; limited: boolean }[] {
  // Parsing is the slow part, and most sources limit no height.
  if (!source.includes("max-h-")) return [];
  return Object.entries(MENUS)
    .filter(([menu]) => source.includes(`<${menu}`))
    .flatMap(([menu, kind]) =>
      svelteElements(source, menu).flatMap(({ start, end }) => {
        const openingTag = source.slice(start, end).match(/^[\s\S]*?[^=]>/)?.[0] ?? "";
        return (openingTag.match(/max-h-[^\s"'`]+/g) ?? []).map((height) => ({
          height,
          limited: height.includes(`--bits-${kind}-content-available-height`),
        }));
      })
    );
}

const packages = fileURLToPath(new URL("../../../../../", import.meta.url));

describe("the height of a menu", () => {
  it(
    "is limited to the room in the window wherever a menu sets its own",
    { timeout: TREE_SCAN_TIMEOUT_MS },
    () => {
      const heights = packageSourceFiles(packages, { extensions: [".svelte"] }).flatMap((file) =>
        heightsOf(readFileSync(file, "utf8")).map(({ height, limited }) => ({
          height: `${relative(packages, file).replaceAll("\\", "/")}: ${height}`,
          limited,
        }))
      );

      expect(heights.length).toBeGreaterThan(0);
      expect(heights.filter(({ limited }) => !limited)).toEqual([]);
    }
  );

  it("is read from the menu's own tag, past a handler", () => {
    expect(
      heightsOf(
        `<Select.Content onclick={() => {}} class="max-h-72"><p class="max-h-4">a</p></Select.Content>`
      )
    ).toEqual([{ height: "max-h-72", limited: false }]);
  });

  it("is not limited by the variable of another kind of menu", () => {
    const menu = (kind: string) =>
      `<DropdownMenu.Content class="max-h-(--bits-${kind}-content-available-height)" />`;

    expect(heightsOf(menu("menu"))[0].limited).toBe(false);
    expect(heightsOf(menu("dropdown-menu"))[0].limited).toBe(true);
  });
});
