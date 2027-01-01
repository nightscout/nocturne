import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "../test-utils/source-files";
import { svelteScripts } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A button or link with nothing but an icon has a name, which a screen reader says in its place.
 * The words are not judged: an expression, a snippet from outside and a component that is no icon
 * count as a name, since what they show is not known here.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

const CONTROL_ELEMENTS = ["button", "a"];
const CONTROL_COMPONENT = /(?:Button|Trigger|Toggle|Close|Cancel|Action|Item)$/;
const NAMING_ATTRIBUTES = ["aria-label", "aria-labelledby", "title"];

interface TemplateNode {
  type: string;
  name: string;
  start: number;
  data: string;
  attributes?: { type: string; name?: string; value?: unknown; start: number; end: number }[];
  fragment: Fragment;
  /** The name of a snippet, or the call that renders one. */
  expression: { name?: string; callee?: { name?: string } };
  /** What a snippet or a loop holds. */
  body: Fragment;
  consequent: Fragment;
  alternate: Fragment | null;
}

interface Fragment {
  nodes: TemplateNode[];
}

/** An attribute's text, or undefined when it is missing or holds code. */
function literal(node: TemplateNode, name: string): string | undefined {
  const value = node.attributes?.find((a) => a.type === "Attribute" && a.name === name)?.value;
  const parts = value as TemplateNode[] | undefined;
  return Array.isArray(parts) && parts.every((part) => part.type === "Text")
    ? parts.map((part) => part.data).join("")
    : undefined;
}

const has = (node: TemplateNode, name: string) =>
  node.attributes?.some((a) => a.type === "Attribute" && a.name === name) &&
  literal(node, name)?.trim() !== "";

const isNamed = (node: TemplateNode) => NAMING_ATTRIBUTES.some((name) => has(node, name));

/** The names under which a file imports icons. */
function iconImports(text: string): Set<string> {
  const names = new Set<string>();
  for (const { file } of svelteScripts(text)) {
    for (const statement of file.statements) {
      if (!ts.isImportDeclaration(statement)) continue;
      if (!(statement.moduleSpecifier as ts.StringLiteral).text.startsWith("@lucide/svelte"))
        continue;
      const clause = statement.importClause;
      if (clause?.name) names.add(clause.name.text);
      if (clause?.namedBindings && ts.isNamespaceImport(clause.namedBindings)) {
        names.add(clause.namedBindings.name.text);
      } else if (clause?.namedBindings) {
        for (const element of clause.namedBindings.elements) names.add(element.name.text);
      }
    }
  }
  return names;
}

/** What each snippet of a file holds, by its name. */
function collectSnippets(value: unknown, into: Map<string, Fragment>): void {
  if (typeof value !== "object" || value === null) return;
  const node = value as TemplateNode;
  if (node.type === "SnippetBlock" && node.expression.name) {
    into.set(node.expression.name, node.body);
  }
  Object.values(value).forEach((child) => collectSnippets(child, into));
}

function offences(text: string): string[] {
  const icons = iconImports(text);
  const snippets = new Map<string, Fragment>();
  const found: string[] = [];
  const isIcon = (node: TemplateNode) =>
    node.type === "Component"
      ? icons.has(node.name.split(".")[0]) || /icon$/i.test(node.name)
      : node.name === "svg" || (node.name === "img" && !has(node, "alt"));

  const showsIcon = ({ nodes }: Fragment): boolean =>
    nodes.some(
      (node) =>
        isIcon(node) ||
        [node.fragment, node.body, node.consequent, node.alternate].some(
          (inner) => !!inner?.nodes && showsIcon(inner)
        )
    );

  /** Whether its class takes it off the screen, and out of what is read, in some state or width. */
  const isHidden = (node: TemplateNode) => {
    const at = node.attributes?.find((a) => a.type === "Attribute" && a.name === "class");
    return (
      !!at &&
      text
        .slice(at.start, at.end)
        .split(/[\s"'`{}]+/)
        .some((name) => /(?:^|:)hidden$/.test(name) && !name.startsWith("print:"))
    );
  };

  /** Whether the fragment says something in each of its states. */
  const speaks = ({ nodes }: Fragment): boolean => nodes.some(says);
  const says = (node: TemplateNode): boolean => {
    switch (node.type) {
      case "Text":
        return node.data.trim() !== "";
      case "ExpressionTag":
      case "HtmlTag":
      case "AwaitBlock":
        return true;
      case "RenderTag": {
        const snippet = snippets.get(node.expression.callee?.name ?? "");
        return !snippet || speaks(snippet);
      }
      case "IfBlock":
        return speaks(node.consequent) && node.alternate !== null && speaks(node.alternate);
      case "EachBlock":
      case "SnippetBlock":
        return speaks(node.body);
      case "KeyBlock":
      case "SvelteBoundary":
        return speaks(node.fragment);
      case "RegularElement":
      case "SvelteElement":
        if (literal(node, "aria-hidden") === "true" || node.name === "svg") return false;
        if (isNamed(node) || (node.name === "img" && has(node, "alt"))) return true;
        return !isHidden(node) && speaks(node.fragment);
      case "Component":
        if (isNamed(node)) return true;
        if (isIcon(node)) return false;
        return node.fragment.nodes.some(({ type, data }) => type !== "Text" || data.trim() !== "")
          ? speaks(node.fragment)
          : true;
      default:
        return false;
    }
  };

  /** @param named Whether a component around gives its name to the element that takes its props. */
  const visit = (value: unknown, named: boolean): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as TemplateNode;
    const isComponent = node.type === "Component";
    const isControl = isComponent
      ? CONTROL_COMPONENT.test(node.name)
      : node.type === "RegularElement" &&
        (CONTROL_ELEMENTS.includes(node.name) || literal(node, "role") === "button");
    // A component with a `child` snippet renders what the snippet holds, which is read by itself.
    const rendersChild =
      isComponent &&
      node.fragment.nodes.some((n) => n.type === "SnippetBlock" && n.expression.name === "child");
    const takesProps = node.attributes?.some((a) => a.type === "SpreadAttribute") ?? false;

    if (
      isControl &&
      !rendersChild &&
      !isNamed(node) &&
      !(isComponent && has(node, "label")) &&
      !(takesProps && named) &&
      showsIcon(node.fragment) &&
      !speaks(node.fragment)
    ) {
      found.push(`${text.slice(0, node.start).split("\n").length}: <${node.name}> has no name`);
    }
    const inner = rendersChild ? isNamed(node) || (takesProps && named) : named && !isControl;
    Object.values(value).forEach((child) => visit(child, inner));
  };
  const { fragment } = parse(text, { modern: true });
  collectSnippets(fragment, snippets);
  visit(fragment, false);
  return found;
}

describe("icon buttons", () => {
  it(
    "each has a name",
    () => {
      const files = sourceFiles(SRC, { extensions: [".svelte"] }).filter(
        (path) => !path.endsWith(".test.svelte")
      );
      expect(files).not.toHaveLength(0);
      expect(
        files.flatMap((path) =>
          offences(readFileSync(path, "utf8")).map((o) => `${path.slice(SRC.length)}:${o}`)
        )
      ).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  const offencesIn = (template: string) =>
    offences(
      `<script lang="ts">import X from "@lucide/svelte/icons/x"; import { Trash2 as Bin } from "@lucide/svelte";</script>${template}`
    );

  it.each([
    ["<Button><X /></Button>"],
    ["<Button><Bin /></Button>"],
    ["<Button><RowIcon /></Button>"],
    ["<Button><row.icon /></Button>"],
    ["<button><svg></svg></button>"],
    ['<button><img src="a" alt="" /></button>'],
    ["<a href='/'><div><X /></div></a>"],
    ['<Button aria-label=""><X /></Button>'],
    ['<Button><X /><span aria-hidden="true">x</span></Button>'],
    ['<Button><X /><span class="hidden sm:inline">Close</span></Button>'],
    ["<Button><X /><span class={cn('group-data-[collapsible=icon]:hidden')}>Close</span></Button>"],
    ["{#snippet edge()}<b></b>{/snippet}<Button>{@render edge()}<X /></Button>"],
    ['<div role="button"><X /></div>'],
    ["<Button><X />{#if open}Close{/if}</Button>"],
    ["<Button>{#if busy}<X />{:else}<Bin /> Delete{/if}</Button>"],
    ["<Dialog.Close><X /></Dialog.Close>"],
    [
      "<Menu.Trigger>{#snippet child({ props })}<Button {...props}><X /></Button>{/snippet}</Menu.Trigger>",
    ],
    ['<Card aria-label="a"><Button {...props}><X /></Button></Card>'],
  ])("finds %s", (template) => {
    expect(offencesIn(template)).toHaveLength(1);
  });

  it.each([
    ["<Button><X /> Close</Button>"],
    ['<Button aria-label="Close"><X /></Button>'],
    ["<Button aria-label={name}><X /></Button>"],
    ['<Button title="Close"><X /></Button>'],
    ['<Button><X /><span class="sr-only">Close</span></Button>'],
    ["<Button><X />{name}</Button>"],
    ["<Button><X />{@render children()}</Button>"],
    ["{#snippet name()}Close{/snippet}<Button><X />{@render name()}</Button>"],
    ['<Button><X /><span class="print:hidden">Close</span></Button>'],
    ['<button><img src="a" alt="Close" /></button>'],
    ["<Button>{#if busy}<X /> Wait{:else}<Bin /> Delete{/if}</Button>"],
    ['<HoldButton label="Snooze">{#snippet icon()}<X />{/snippet}</HoldButton>'],
    [
      '<Menu.Trigger aria-label="More">{#snippet child({ props })}<Button {...props}><X /></Button>{/snippet}</Menu.Trigger>',
    ],
    ["<Card><X /></Card>"],
  ])("allows %s", (template) => {
    expect(offencesIn(template)).toEqual([]);
  });
});
