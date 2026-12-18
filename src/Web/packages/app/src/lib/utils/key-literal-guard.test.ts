import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { Key } from "@nocturne/ui/keys";
import { packageSourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * wuchale extracts a string literal that looks like a word, so `e.key === "Enter"` in a component
 * is translated and the handler stops matching in another locale. Key names come from `Key` in
 * `@nocturne/ui/keys`, a plain module wuchale never reads.
 *
 * This reads the syntax tree and keys on the literal, not the receiver: any `<anything>.key` or
 * bare `key` compared with, `case`d on, or `includes`-tested against a DOM key name is an offence,
 * so a keyboard event under any name is seen and a StorageEvent key compared with a storage key is
 * not. A comment or a string holding such a comparison is not one. It checks `.svelte` and
 * `.svelte.{js,ts}` files, the ones wuchale extracts from.
 *
 * It does not see a key copied into another name first (`const k = e.key`), an array or set held in
 * a variable, or a key map with quoted key-name properties (`{ "Enter": go }[e.key]`), which
 * wuchale also extracts. Compare `e.key` with `Key` directly.
 */
const PACKAGES = fileURLToPath(new URL("../../../..", import.meta.url));

const NAMED_KEYS =
  /^(?:Arrow(?:Up|Down|Left|Right)|Page(?:Up|Down)|Home|End|Enter|Escape|Esc|Tab|Backspace|Delete|Insert|Shift|Control|Alt|Meta|F\d{1,2}|Spacebar)$/;
const KEY_VALUES = new Set<string>(Object.values(Key));

const isKeyName = (node: ts.Node) =>
  (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) &&
  (KEY_VALUES.has(node.text) || NAMED_KEYS.test(node.text));

/** `key` or `<anything>.key`, with `.toLowerCase()` after it or not. */
function isKeyRef(node: ts.Node): boolean {
  if (ts.isCallExpression(node)) {
    return (
      node.arguments.length === 0 &&
      ts.isPropertyAccessExpression(node.expression) &&
      node.expression.name.text === "toLowerCase" &&
      isKeyRef(node.expression.expression)
    );
  }
  return (
    (ts.isIdentifier(node) && node.text === "key") ||
    (ts.isPropertyAccessExpression(node) && node.name.text === "key")
  );
}

const COMPARISONS = [
  ts.SyntaxKind.EqualsEqualsToken,
  ts.SyntaxKind.EqualsEqualsEqualsToken,
  ts.SyntaxKind.ExclamationEqualsToken,
  ts.SyntaxKind.ExclamationEqualsEqualsToken,
];

function offences(fileName: string, source: string): string[] {
  const found: string[] = [];

  forEachCodeNode(codeRoots(fileName, source), (node, { file }) => {
    const record = (text: string) => found.push(text.replace(/\s+/g, " "));
    if (
      ts.isBinaryExpression(node) &&
      COMPARISONS.includes(node.operatorToken.kind) &&
      ((isKeyRef(node.left) && isKeyName(node.right)) ||
        (isKeyName(node.left) && isKeyRef(node.right)))
    ) {
      record(node.getText(file));
    } else if (ts.isCaseClause(node) && isKeyName(node.expression)) {
      record(`case ${node.expression.getText(file)}:`);
    } else if (
      ts.isCallExpression(node) &&
      ts.isPropertyAccessExpression(node.expression) &&
      node.expression.name.text === "includes" &&
      ts.isArrayLiteralExpression(node.expression.expression) &&
      node.expression.expression.elements.some(isKeyName) &&
      node.arguments.length === 1 &&
      isKeyRef(node.arguments[0])
    ) {
      record(node.getText(file));
    }
  });

  return found;
}

describe("key names in wuchale-extracted files", () => {
  it(
    "compares KeyboardEvent.key through Key, never a string literal",
    () => {
      const found = packageSourceFiles(PACKAGES, {
        extensions: [".svelte", ".svelte.js", ".svelte.ts"],
        skip: ["dist", "build"],
      })
        .filter((file) => !/\.test\./.test(basename(file)))
        .flatMap((file) =>
          offences(file, readFileSync(file, "utf8")).map((line) => `${file}: ${line}`)
        );

      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("recognises a literal comparison", () => {
    for (const line of [
      `if (e.key === "Enter") go();`,
      `if (e.key === ' ') go();`,
      `if ("Enter" === e.key) go();`,
      `if (props.event.key === 'Escape') close();`,
      `if (e.key.toLowerCase() === "p") print();`,
      `switch (x) { case "ArrowDown": go(); }`,
      `if (["Enter", " "].includes(e.key)) go();`,
      `if (keyEvent.key === "Enter") go();`,
      `if (e.key ===\n    "Enter") go();`,
      `if (["Home", "End"]\n  .includes(e.key)) go();`,
      "if (e.key === `Tab`) go();",
    ]) {
      expect(offences("a.svelte.ts", line), line).toHaveLength(1);
    }
  });

  it("recognises a literal comparison in markup", () => {
    for (const markup of [
      `<input onkeydown={(event) => event.key !== "Escape" && stay()} />`,
      `<input onkeydown={({ key }) => key === "Escape" && close()} />`,
      `<input onkeydown={(event) => { switch (event.key) { case "Enter": go(); } }} />`,
    ]) {
      expect(offences("a.svelte", markup), markup).toHaveLength(1);
    }
  });

  it("recognises a literal comparison in a Svelte script", () => {
    expect(offences("a.svelte", `<script>if (e.key === "Enter") go();</script>`)).toHaveLength(1);
  });

  it("accepts Key and a non-keyboard key field", () => {
    for (const line of [
      `if (e.key === Key.Enter) go();`,
      `(c) => c.key === "notify"`,
      `const e = row.key;`,
      `if (e.key === "nocturne-color-theme") apply();`,
      `switch (x) { case "notify": go(); }`,
      `if (["notify", "mute"].includes(e.key)) go();`,
      `if (["Enter"].includes(name)) go();`,
    ]) {
      expect(offences("a.svelte.ts", line), line).toEqual([]);
    }
  });

  it("does not count a comparison written in a comment or a string", () => {
    for (const line of [
      `// if (e.key === "Enter") go();`,
      `/* case "Escape": */ const a = 1;`,
      `const note = 'e.key === "Enter"';`,
      `const note = "if (['Enter'].includes(e.key)) go();";`,
      'const note = `case "ArrowUp": ${e.key}`;',
    ]) {
      expect(offences("a.svelte.ts", line), line).toEqual([]);
    }
    expect(offences("a.svelte", `<!-- {e.key === "Enter"} -->\n<p>e.key === "Enter"</p>`)).toEqual(
      []
    );
  });
});
