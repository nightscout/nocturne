import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { compile, parse } from "svelte/compiler";
import ts from "typescript";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * No component renders an inline script or an inline event handler (content-security-policy.ts). A
 * component of a package outside this workspace is not read; `page-policy.e2e-spec.ts` sees what
 * those render on the pages it opens.
 */
const APP = fileURLToPath(new URL("../../..", import.meta.url));
/** Every place the app takes components from. */
const ROOTS = [
  "src",
  "node_modules/@nocturne/ui/src",
  "node_modules/@nocturne/charts/src",
  "node_modules/@nocturne/coach/src",
  "node_modules/@nocturne/cms/src/translations",
  "node_modules/water-ui/src",
].map((root) => join(APP, root));

/** Svelte's own list (`is_load_error_element`), which it does not export. */
const LOADING_ELEMENTS = [
  "body",
  "embed",
  "iframe",
  "img",
  "link",
  "object",
  "script",
  "style",
  "track",
];

interface TemplateNode {
  type: string;
  name: string;
  start: number;
  attributes: { type: string; name?: string }[];
}

/** Whether a script holds JSON, which the browser does not run. */
const isDataBlock = (text: string, { start }: TemplateNode) =>
  /^<script\b[^>]*\btype=["']application\/(?:ld\+)?json["']/.test(text.slice(start));

function offences(text: string): string[] {
  const found: string[] = [];
  const line = (at: number) => text.slice(0, at).split("\n").length;

  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as TemplateNode;
    if (node.type === "RegularElement") {
      const has = (type: string, name?: string) =>
        node.attributes.some((a) => a.type === type && (name === undefined || a.name === name));
      if (
        LOADING_ELEMENTS.includes(node.name) &&
        (has("Attribute", "onload") ||
          has("Attribute", "onerror") ||
          has("SpreadAttribute") ||
          has("UseDirective"))
      ) {
        found.push(`${line(node.start)}: inline handler on <${node.name}>`);
      }
      if (node.name === "script" && !has("Attribute", "src") && !isDataBlock(text, node)) {
        found.push(`${line(node.start)}: script without a nonce`);
      }
    }
    Object.values(value).forEach(visit);
  };
  visit(parse(text, { modern: true }).fragment);

  forEachCodeNode(codeRoots("a.svelte", text), (node, root) => {
    if (
      (ts.isStringLiteralLike(node) ||
        ts.isTemplateHead(node) ||
        ts.isTemplateMiddle(node) ||
        ts.isTemplateTail(node)) &&
      /<script\b/i.test(node.text)
    ) {
      found.push(`${line(root.origin + node.getStart(root.file))}: script without a nonce`);
    }
  });
  return found;
}

describe("inline handlers and scripts", () => {
  it(
    "no component renders one",
    () => {
      const found = ROOTS.flatMap((root) => {
        const files = sourceFiles(root, { extensions: [".svelte"] }).filter(
          (path) => !path.endsWith(".test.svelte")
        );
        expect(files, root).not.toHaveLength(0);
        return files.flatMap((path) =>
          offences(readFileSync(path, "utf8")).map((o) => `${path.slice(APP.length)}:${o}`)
        );
      });
      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it.each([
    ["<img src='a' onload={go} />"],
    ["<img src='a' onerror={() => go()} />"],
    ["<img {...props} />"],
    ["<img use:go />"],
    ["<iframe title='a' onload={go}></iframe>"],
    ["<svelte:head><link rel='x' onerror={go} /></svelte:head>"],
  ])("names the handler Svelte writes for %s", (template) => {
    const text = `<script>let { go, props } = $props();</script>${template}`;
    expect(offences(text)).toHaveLength(1);
    expect(compile(text, { generate: "server" }).js.code).toContain('="this.__e=event"');
  });

  it.each([
    ["<img src='a' {@attach go} />"],
    ['<svelte:element this={"img"} {...props} />'],
    ["<button onclick={go}>a</button>"],
    ["<div {...props}></div>"],
    ["<svelte:boundary onerror={go}>a</svelte:boundary>"],
  ])("allows %s, for which Svelte writes none", (template) => {
    const text = `<script>let { go, props } = $props();</script>${template}`;
    expect(offences(text)).toEqual([]);
    expect(compile(text, { generate: "server" }).js.code).not.toContain("this.__e=event");
  });

  it.each([
    ["<svelte:head><script>go();</script></svelte:head>"],
    ["{@html `<script>${source}</${'script'}>`}"],
    ["{@html '<script>go()</' + 'script>'}"],
  ])("names the script in %s", (template) => {
    expect(offences(template)).toHaveLength(1);
  });

  it.each([
    ['<script src="/a.js"></script>'],
    ['<script type="application/json">{"a":1}</script>'],
  ])("allows %s", (script) => {
    expect(offences(`<svelte:head>${script}</svelte:head>`)).toEqual([]);
  });
});
