import { describe, expect, it } from "vitest";
import { remarkCodeBlocks } from "./remark-code-blocks.js";

type Node = { type: string; value?: string; lang?: string; children?: Node[] };

function run(tree: Node) {
  remarkCodeBlocks()(tree);
  return tree;
}

const code = (value: string): Node => ({ type: "code", lang: "yaml", value });

describe("remarkCodeBlocks", () => {
  it("renders a fenced block with the copyable code block", () => {
    const block = code("services:\n  api: {}");
    run({
      type: "root",
      children: [{ type: "html", value: '<script lang="ts">\n</script>' }, block],
    });
    expect(block).toEqual({
      type: "html",
      lang: "yaml",
      value: '<FencedCodeBlock code={"services:\\n  api: {}"} />',
    });
  });

  it("reaches a block nested in a list", () => {
    const block = code("docker compose up -d");
    run({
      type: "root",
      children: [{ type: "list", children: [{ type: "listItem", children: [block] }] }],
    });
    expect(block.type).toBe("html");
  });

  it("imports the component into the instance script, not the module script", () => {
    const module = { type: "html", value: '<script context="module">\n</script>' };
    const instance = { type: "html", value: '<script lang="ts">\n\timport X from "x";\n</script>' };
    run({ type: "root", children: [module, instance, code("ls")] });
    expect(module.value).toBe('<script context="module">\n</script>');
    expect(instance.value).toBe(
      '<script lang="ts">\n\timport FencedCodeBlock from \'#lib/components/docs/CodeBlock.svelte\';\n\timport X from "x";\n</script>'
    );
  });

  it("adds a script to a page that has none", () => {
    const tree = run({ type: "root", children: [code("ls")] });
    expect(tree.children?.[0]).toEqual({
      type: "html",
      value:
        "<script>\n\timport FencedCodeBlock from '#lib/components/docs/CodeBlock.svelte';\n</script>",
    });
  });

  it("leaves a page with no code block alone", () => {
    const tree = run({ type: "root", children: [{ type: "paragraph", children: [] }] });
    expect(tree.children).toHaveLength(1);
  });
});
