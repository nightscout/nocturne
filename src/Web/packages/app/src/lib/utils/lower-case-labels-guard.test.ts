import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { lowerCaseLabels } from "../test-utils/lower-case-labels";
import { sourceFiles, UI_SRC } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A label that starts in lower case stays English in every language: see `lowerCaseLabels` for what
 * counts and what it does not see. Start it with a capital, or put a `@wc-include` comment before
 * it: `placeholder={/* @wc-include *\/ "any"}`. The copy lint does not allow "e.g.": write "For
 * example, 70".
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

const UNIT = "a unit written the same in every language";
const EXAMPLE = "an example of a name or an address, which takes only these letters";
const CODE = "a value the person types or reads as code";

/** Texts that are the same in every language. */
const ALLOWED: Record<string, string> = {
  g: UNIT,
  ms: UNIT,
  "mmol/mol": UNIT,
  "mmol/mol (IFCC)": UNIT,
  "your-username": EXAMPLE,
  "my-instance": EXAMPLE,
  octocat: EXAMPLE,
  nightscout: EXAMPLE,
  "openid profile email": CODE,
  readable: CODE,
  null: CODE,
  notes: "the name of a collection in the realtime store, not shown",
};

const labelsIn = (source: string, path = "a.svelte") =>
  lowerCaseLabels(path, source).map(({ text }) => text);

describe("labels that start in lower case", () => {
  it(
    "are nowhere in the app or in @nocturne/ui, except the texts listed here",
    () => {
      const files = [SRC, UI_SRC]
        .flatMap((root) =>
          sourceFiles(root, {
            extensions: [".svelte", ".svelte.ts"],
            skip: ["generated", "test-stubs", "test-utils", "test-fixtures"],
          })
        )
        .filter((path) => !/\.(?:test|spec)\.|test-harness|test-stub/.test(basename(path)));
      expect(files.length).toBeGreaterThan(500);

      const labels = files.flatMap((path) => lowerCaseLabels(path, readFileSync(path, "utf8")));
      const offences = labels
        .filter(({ text }) => !Object.hasOwn(ALLOWED, text))
        .map(
          ({ path, line, text }) => `${relative(SRC, path).replaceAll("\\", "/")}:${line}: ${text}`
        );
      expect(
        offences,
        "start each text with a capital, put @wc-include before it, or add it to ALLOWED with a reason"
      ).toEqual([]);

      const shown = new Set(labels.map(({ text }) => text));
      const unused = Object.keys(ALLOWED).filter((text) => !shown.has(text));
      expect(unused, "remove these from ALLOWED").toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it.each([
    [`<Pill label="min ago" />`, ["min ago"]],
    [`<Input placeholder="e.g. 70" />`, ["e.g. 70"]],
    [`<Input placeholder={fill ? "e.g. 85" : "e.g. 62"} />`, ["e.g. 85", "e.g. 62"]],
    [`<Icon aria-label={name ?? "changed to"} />`, ["changed to"]],
    [`<Strip figures={[{ label: "Steps", unit: "steps/day" }]} />`, ["steps/day"]],
    [`<span>{on ? "active" : "inactive"}</span>`, ["active", "inactive"]],
    [`<b>{carbs ?? "n/a"}</b>`, ["n/a"]],
    [`{@render row(hour, "in range")}`, ["in range"]],
    ["<script>const f = (n) => ({ note: `avg ${n}U each` });</script>", ["avg {0}U each"]],
  ])("are found in %s", (source, texts) => {
    expect(labelsIn(source)).toEqual(texts);
  });

  it("are found in a module", () => {
    expect(labelsIn(`const f = () => ({ hint: "per night" });`, "a.svelte.ts")).toEqual([
      "per night",
    ]);
  });

  it("are given with their line", () => {
    expect(lowerCaseLabels("a.svelte", `<p>Text</p>\n<Pill\n  label={"min ago"} />`)).toEqual([
      { path: "a.svelte", line: 3, text: "min ago" },
    ]);
  });

  it.each([
    `<Input placeholder={/* @wc-include */ "e.g. 70"} />`,
    `<span>{/* @wc-include */ on ? "active" : "inactive"}</span>`,
    `<Input placeholder={/* @wc-ignore */ "octocat"} />`,
    "<script>const f = () => [{\n// @wc-include\nunit: 'nights' }];</script>",
    `<Pill label="Pump" class="text-xs font-medium" />`,
    `<Input placeholder="https://example.com" />`,
    `<Input placeholder="key:value" />`,
    `<Field unit="mg/dL" id="glucose" type="number" />`,
    `{@render none("above")}`,
    `<p>of {count} nights</p>`,
  ])("are not in %s", (source) => {
    expect(labelsIn(source)).toEqual([]);
  });
});
