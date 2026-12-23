import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { svelteElements } from "#lib/test-utils/source-parse.js";

/**
 * A menu's own `max-h-*` replaces the shared limit to the room in the window, so it has to hold that
 * limit itself: without it, the last items of a menu in a low window cannot be reached.
 */
const MENUS = [
  "DropdownMenu.Content",
  "DropdownMenu.SubContent",
  "ContextMenu.Content",
  "ContextMenu.SubContent",
  "Select.Content",
];

function heightsOf(source: string): string[] {
  return MENUS.flatMap((menu) => svelteElements(source, menu)).flatMap(({ start, end }) => {
    const openingTag = source.slice(start, end).match(/^[\s\S]*?[^=]>/)?.[0] ?? "";
    return openingTag.match(/max-h-[^\s"'`]+/g) ?? [];
  });
}

const packages = fileURLToPath(new URL("../../../../../", import.meta.url));

describe("the height of a menu", () => {
  it("is limited to the room in the window wherever a menu sets its own", () => {
    const heights = packageSourceFiles(packages, { extensions: [".svelte"] }).flatMap((file) =>
      heightsOf(readFileSync(file, "utf8")).map(
        (height) => `${relative(packages, file).replaceAll("\\", "/")}: ${height}`
      )
    );

    expect(heights.length).toBeGreaterThan(0);
    expect(heights.filter((height) => !height.includes("content-available-height"))).toEqual([]);
  });

  it("is read from the menu's own tag, past a handler", () => {
    expect(
      heightsOf(
        `<Select.Content onclick={() => {}} class="max-h-72"><p class="max-h-4">a</p></Select.Content>`
      )
    ).toEqual(["max-h-72"]);
  });
});
