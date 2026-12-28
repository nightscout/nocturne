/**
 * Renders every fenced code block of a markdown page with `CodeBlock`, so each one has the copy
 * button the hand-written pages give theirs. mdsvex's own highlighter emits a bare `<pre>`; this
 * runs before it and leaves it no code to highlight.
 *
 * The page needs the component in scope, so the import goes into the page's instance script, or
 * into a new one when it has none.
 */

const COMPONENT = "FencedCodeBlock";
const IMPORT = `import ${COMPONENT} from '#lib/components/docs/CodeBlock.svelte';`;

/** @typedef {{ type: string; value?: string; children?: MdastNode[] }} MdastNode */

/** A `<script>` that is not the module script. */
const INSTANCE_SCRIPT = /^<script(?![^>]*\b(?:context\s*=\s*["']module["']|module\b))[^>]*>/;

/**
 * The text as a JavaScript template literal on one line. It is not a string literal, because
 * `rehypeReaderSite` puts the reader's domain into it.
 *
 * @param {string} text
 */
function templateLiteral(text) {
  const body = JSON.stringify(text).slice(1, -1).replaceAll("`", "\\`").replaceAll("${", "\\${");
  return "`" + body + "`";
}

export function remarkCodeBlocks() {
  /** @param {MdastNode} tree */
  return (tree) => {
    let found = false;
    /** @param {MdastNode} node */
    const visit = (node) => {
      for (const child of node.children ?? []) {
        if (child.type === "code") {
          child.type = "html";
          child.value = `<${COMPONENT} code={${templateLiteral(child.value ?? "")}} />`;
          found = true;
        } else {
          visit(child);
        }
      }
    };
    visit(tree);
    if (!found) return;

    const children = tree.children ?? [];
    const script = children.find(
      (child) => child.type === "html" && INSTANCE_SCRIPT.test(child.value ?? "")
    );
    if (script) {
      script.value = (script.value ?? "").replace(
        INSTANCE_SCRIPT,
        (open) => `${open}\n\t${IMPORT}`
      );
    } else {
      children.unshift({ type: "html", value: `<script>\n\t${IMPORT}\n</script>` });
      tree.children = children;
    }
  };
}
