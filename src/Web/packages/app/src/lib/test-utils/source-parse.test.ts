import ts from "typescript";
import { describe, expect, it } from "vitest";
import {
  codeRoots,
  forEachCodeNode,
  parseTemplateCode,
  parseTypeScript,
  svelteElements,
  svelteScripts,
  svelteTemplateExpressions,
} from "./source-parse";

const sources = (text: string) =>
  svelteTemplateExpressions(text).map((each) => each.node.getText(each.file));

describe("parseTypeScript", () => {
  it("keeps the parent links the guards walk up", () => {
    const file = parseTypeScript("a.ts", "const a = f(1);");
    const call = (file.statements[0] as ts.VariableStatement).declarationList.declarations[0]
      .initializer as ts.CallExpression;

    expect(call.parent.parent.parent).toBe(file.statements[0]);
  });

  it("reads TypeScript syntax", () => {
    const file = parseTypeScript("a.ts", "const a = <string>b;");
    const initializer = (file.statements[0] as ts.VariableStatement).declarationList.declarations[0]
      .initializer!;

    expect(ts.isTypeAssertionExpression(initializer)).toBe(true);
  });
});

describe("svelteScripts", () => {
  it("reads a bare lang attribute as JavaScript", () => {
    expect(svelteScripts("<script lang>let a;</script>")[0].lang).toBe("js");
  });

  it("reads a script whose attribute holds a greater-than sign", () => {
    const text = `<script lang="ts" generics="T extends Map<K, V>">
  const shown = rows.filter((row) => row.ok);
</script>
<p>{shown}</p>`;

    const scripts = svelteScripts(text);
    const [script] = scripts;

    expect(scripts).toHaveLength(1);
    expect(script.lang).toBe("ts");
    expect(script.code).toBe("\n  const shown = rows.filter((row) => row.ok);\n");
    expect([script.start, script.end]).toEqual([0, text.indexOf("</script>") + "</script>".length]);
    expect(text.slice(script.codeStart, script.codeStart + script.code.length)).toBe(script.code);
    expect(script.file.statements).toHaveLength(1);
  });

  it("returns the module script and the instance script, in file order", () => {
    const text = `<script lang="ts">let b = 2;</script>
<script module>export const a = 1;</script>`;

    const scripts = svelteScripts(text);

    expect(scripts.map((script) => script.module)).toEqual([false, true]);
    expect(scripts.map((script) => script.lang)).toEqual(["ts", "js"]);
    expect(scripts.map((script) => script.code)).toEqual(["let b = 2;", "export const a = 1;"]);
  });

  it("reads the legacy module context as a module script", () => {
    expect(svelteScripts(`<script context="module">export const a = 1;</script>`)[0].module).toBe(
      true
    );
  });

  it("returns nothing for a file with no script", () => {
    expect(svelteScripts("<p>hello</p>")).toEqual([]);
  });
});

describe("svelteTemplateExpressions", () => {
  it("reads a call in an each block, an attribute and a mustache tag", () => {
    const text = `<script lang="ts">let rows = [];</script>
{#each rows.filter(isFlagged) as row (row.id)}
  <p class={row.tags.sort()} title="a {row.name.trim()} b">{row.label()}</p>
{/each}`;

    expect(sources(text)).toEqual([
      "rows.filter(isFlagged)",
      "row",
      "row.id",
      "row.tags.sort()",
      "row.name.trim()",
      "row.label()",
    ]);
  });

  it("reads the condition of an if block, a const tag, a render tag and a snippet parameter", () => {
    const text = `{#if a.some(b)}x{:else if c.every(d)}y{/if}
{#snippet row(item = make())}{@const z = item.items.map(q)}{@render row(next())}{/snippet}`;

    expect(sources(text)).toEqual([
      "a.some(b)",
      "c.every(d)",
      "row",
      "item = make()",
      "const z = item.items.map(q)",
      "row(next())",
    ]);
  });

  it("reads directive and spread values", () => {
    const text = `<input bind:value={form.name} use:action={options()} onclick={() => run()} {...rest.pick()} />`;

    expect(sources(text)).toEqual(["form.name", "options()", "() => run()", "rest.pick()"]);
  });

  it("reads an await block and a key block", () => {
    const text = `{#await load.then(show) then value}{value}{:catch error}{error}{/await}{#key id.get()}k{/key}`;

    expect(sources(text)).toEqual([
      "load.then(show)",
      "value",
      "value",
      "error",
      "error",
      "id.get()",
    ]);
  });

  it("reads a component and its props, and svelte elements", () => {
    const text = `<Card items={rows.slice(1)} {title}><svelte:element this={tag()} /></Card>`;

    expect(sources(text)).toEqual(["rows.slice(1)", "title", "tag()"]);
  });

  it("does not read a call in an HTML comment, text, a script or a style", () => {
    const text = `<script>const a = rows.filter(x);</script>
<!-- rows.sort() -->
<p>rows.filter(x) and text</p>
<style>p::after { content: "rows.sort()"; }</style>`;

    expect(sources(text)).toEqual([]);
  });

  it("gives each expression's offset in the file and a node that reads its own text", () => {
    const text = `<p>{a}</p>\n{#each rows.filter(isFlagged) as row}{/each}`;

    const call = svelteTemplateExpressions(text).find((each) =>
      each.node.getText(each.file).startsWith("rows.filter")
    );

    expect(call && text.slice(call.start, call.end)).toBe("rows.filter(isFlagged)");
    expect(call && ts.isCallExpression(call.node)).toBe(true);
  });

  it("gives where each expression's file begins in the .svelte file", () => {
    const text = `<script lang="ts"></script><p>{a}</p>\n{#snippet row(item: Item = make())}{@const z = f(item)}{/snippet}\n{b.map(c)}`;

    for (const each of svelteTemplateExpressions(text)) {
      const at = each.origin + each.node.getStart(each.file);
      expect(text.slice(at, at + each.node.getWidth(each.file))).toBe(each.node.getText(each.file));
    }
  });

  it("reads TypeScript in markup", () => {
    const text = `<script lang="ts">let a: unknown;</script>{(a as string[]).filter(Boolean)}`;

    expect(sources(text)).toEqual(["(a as string[]).filter(Boolean)"]);
  });
});

describe("template nodes that are not code", () => {
  it("reads the code in every kind of template node and nothing else", () => {
    const text = `<svelte:head><title>{page.title()}</title></svelte:head>
<svelte:boundary onerror={report()}>{@html markup()}</svelte:boundary>
<slot name={slot()} />
<Card let:item={row} class:active={isActive()} style:color={tint()} on:click={press()}
  transition:fade={fadeOptions()} animate:flip={flipOptions()} {@attach attach()} />
{@debug traced}`;

    expect(sources(text)).toEqual([
      "page.title()",
      "report()",
      "markup()",
      "slot()",
      "row",
      "isActive()",
      "tint()",
      "press()",
      "fadeOptions()",
      "flipOptions()",
      "attach()",
      "traced",
    ]);
  });
});

describe("parseTemplateCode", () => {
  it("reads an expression, whose braces are an object", () => {
    const { node, file } = parseTemplateCode("{ a: f() }");

    expect(ts.isObjectLiteralExpression(node)).toBe(true);
    expect(node.getText(file)).toBe("{ a: f() }");
  });

  it("reads a typed parameter, which is not an expression", () => {
    const { node } = parseTemplateCode("item: Item = make()");

    expect(ts.isParameter(node)).toBe(true);
  });

  it("reads a declaration, which is neither", () => {
    const { node } = parseTemplateCode("const a = f()");

    expect(ts.isVariableStatement(node)).toBe(true);
  });

  it("throws for text that is not code", () => {
    expect(() => parseTemplateCode("{#each a as b}")).toThrow("is not an expression");
  });
});

const calledNames = (fileName: string, text: string) => {
  const names: string[] = [];
  forEachCodeNode(codeRoots(fileName, text), (node, { file }) => {
    if (ts.isCallExpression(node)) names.push(node.expression.getText(file));
  });
  return names;
};

describe("codeRoots and forEachCodeNode", () => {
  it("reads a TypeScript file whole", () => {
    expect(calledNames("a.ts", "a(b(1));")).toEqual(["a", "b"]);
  });

  it("reads a Svelte file's scripts and template expressions, and not its text", () => {
    const text = `<script module>mod();</script>
<script lang="ts">inst();</script>
<!-- note() -->
<p>text()</p>
<button onclick={() => click()}>{label()}</button>`;

    expect(calledNames("a.svelte", text)).toEqual(["mod", "inst", "click", "label"]);
  });

  it("puts each root where it lies in the file", () => {
    const text = `<script>\nconst a = f();\n</script>\n<p>{g()}</p>`;

    for (const root of codeRoots("a.svelte", text)) {
      forEachCodeNode([root], (node) => {
        if (!ts.isCallExpression(node)) return;
        const at = root.origin + node.getStart(root.file);
        expect(text.slice(at, at + node.getWidth(root.file))).toBe(node.getText(root.file));
      });
    }
  });

  it("leaves the children of a node whose visit returns false", () => {
    const names: string[] = [];
    forEachCodeNode(codeRoots("a.ts", "a(b(1)); c();"), (node, { file }) => {
      if (!ts.isCallExpression(node)) return;
      names.push(node.expression.getText(file));
      return node.expression.getText(file) === "a" ? false : undefined;
    });

    expect(names).toEqual(["a", "c"]);
  });

  it("reads a .svelte.ts file as TypeScript", () => {
    expect(calledNames("state.svelte.ts", "a();")).toEqual(["a"]);
  });
});

describe("svelteElements", () => {
  it("finds an element and a component by name, in a block and nested", () => {
    const text = `{#if ok}<Text value="a" />{/if}<g><Text>{x}</Text><Other /></g><text>y</text>`;

    const found = svelteElements(text, "Text");

    expect(found.map((each) => text.slice(each.start, each.end))).toEqual([
      '<Text value="a" />',
      "<Text>{x}</Text>",
    ]);
    expect(found.map((each) => each.hasChildren)).toEqual([false, true]);
  });

  it("does not find a name in a comment, a string or a script", () => {
    const text = `<script>const a = "<Text>x</Text>";</script>
<!-- <Text>x</Text> -->
<p title="<Text>x</Text>">&lt;Text&gt;x</p>`;

    expect(svelteElements(text, "Text")).toEqual([]);
  });
});
