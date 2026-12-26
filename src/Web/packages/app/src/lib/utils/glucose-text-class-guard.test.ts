import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

/** A range's fill used as text: too dark or too pale to read on the page in some theme. */
const FILL_AS_TEXT =
  /(?<![\w-])text-glucose-(?:very-low|low|in-range|tight-range|high|very-high)(?![\w-])/g;

const packages = fileURLToPath(new URL("../../../../", import.meta.url));

describe("the colour class of glucose text", () => {
  it(
    "is the text grade of the range or the ink on its fill, never the fill",
    { timeout: TREE_SCAN_TIMEOUT_MS },
    () => {
      const files = packageSourceFiles(packages, { extensions: [".svelte", ".ts"] }).filter(
        (file) => file !== fileURLToPath(import.meta.url)
      );
      const found = files.flatMap((file) =>
        (readFileSync(file, "utf8").match(FILL_AS_TEXT) ?? []).map(
          (name) => `${relative(packages, file).replaceAll("\\", "/")}: ${name}`
        )
      );

      expect(files.length).toBeGreaterThan(100);
      expect(found).toEqual([]);
    }
  );

  it("is told from the classes that hold its name", () => {
    const classes = "print:text-glucose-low text-glucose-low-text text-glucose-low-foreground";
    expect(classes.match(FILL_AS_TEXT)).toEqual(["text-glucose-low"]);
  });
});
