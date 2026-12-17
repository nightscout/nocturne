import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode, svelteTemplateExpressions } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A glucose value or a percentage shown as text is written by one formatter each, so the decimal
 * mark, the trailing zero of "10.0" and the place of the percent sign follow the viewer's locale:
 * `bgText` (or `formatGlucoseText` in `@nocturne/ui` and the charts package) and `wholePercent`,
 * `onePlacePercent`, `fixedPercent`, `typedPercent` (or `formatPercent` in `@nocturne/ui`).
 *
 * This reads the syntax trees of the app, `@nocturne/ui` and `@nocturne/charts` and flags
 *
 * - an interpolation followed by "%" in text: `${x}%` in a template literal, `x + "%"`, `{x}%` in
 *   markup, and `label="{x}%"` on any attribute that is not CSS;
 * - `bg(...)`, `bgValue(...)`, `convertToDisplayUnits(...)`, `formatGlucoseValue(...)` or
 *   `glucoseValue(...)` written into text: a markup text node, a template placeholder,
 *   `String(...)` or the `displayValue` of a glucose indicator. Each gives a number, which drops a
 *   trailing zero and ignores the decimal mark;
 * - a glucose or percent text formatter whose result is the `value` of an `<input type="number">` or
 *   the `toDisplay` of a field, which only takes a plain number: "4,0" empties it.
 *
 * `bg()` stays where a number is wanted: arithmetic, scale domains, the value of a number input.
 *
 * A percent in CSS is not text. It is left alone when it sits in a `style` or `class` attribute, a
 * `style:` or `class:` directive, an SVG length attribute, a property of a CSS name (`width`,
 * `left`, ...), a string that is a colour or gradient function or a CSS declaration, a Tailwind
 * arbitrary value, or a URL-encoded byte.
 *
 * It does not see a figure first copied into another name or a percent sign kept in a constant, an
 * object that holds `unit: "%"` beside a `toFixed` value, or a "%" in a placeholder that is not a
 * string literal. For number inputs it does not see a text helper reaching `value` through a
 * variable or a `toDisplay` given by name (`toDisplay={toText}`), a getter in `bind:value={() =>
 * bgText(v), set}`, or a helper whose own result is split (`formatPercentFigure(v).text`).
 */
const SOURCE_ROOTS = ["../..", "../../../../ui/src", "../../../../charts/src"].map((path) =>
  fileURLToPath(new URL(path, import.meta.url))
);

const GLUCOSE_NUMBERS = new Set([
  "bg",
  "bgValue",
  "convertToDisplayUnits",
  "formatGlucoseValue",
  "glucoseValue",
]);
const PERCENT_FORMATTERS = new Set([
  "wholePercent",
  "onePlacePercent",
  "fixedPercent",
  "typedPercent",
  "formatPercent",
]);
const GLUCOSE_TEXT_FORMATTERS = new Set([
  "bgText",
  "bgEdges",
  "formatGlucoseText",
  "displayGlucoseText",
  "formatDisplayGlucoseText",
]);
/** Props whose value a number input shows as text, so a text formatter there empties it. */
const NUMBER_TEXT_PROPS = new Set(["toDisplay"]);

const TEXT_FORMATTERS = new Set([...PERCENT_FORMATTERS, ...GLUCOSE_TEXT_FORMATTERS]);

const CSS_ATTRIBUTES = new Set([
  "style",
  "class",
  "width",
  "height",
  "x",
  "y",
  "x1",
  "x2",
  "y1",
  "y2",
  "cx",
  "cy",
  "r",
  "rx",
  "ry",
  "offset",
  "stroke-dasharray",
  "stroke-dashoffset",
]);
const CSS_PROPERTIES = new Set([
  ...CSS_ATTRIBUTES,
  "left",
  "top",
  "right",
  "bottom",
  "inset",
  "flexBasis",
  "minWidth",
  "maxWidth",
  "minHeight",
  "maxHeight",
  "fontSize",
  "lineHeight",
  "backgroundSize",
  "backgroundPosition",
  "transform",
  "gridTemplateColumns",
  "gridTemplateRows",
  "clipPath",
]);
const CSS_FUNCTION =
  /\b(?:[a-z-]*gradient|calc|hsla?|rgba?|oklch|oklab|lab|lch|color-mix|translate[XY]?|min|max|clamp|polygon|inset)\(/;
const CSS_DECLARATION =
  /(?:^|[\s;"'{])(?:width|height|min-width|max-width|min-height|max-height|left|top|right|bottom|inset|flex-basis|font-size|line-height|background-size|background-position|transform|grid-template-columns|stroke-dasharray)\s*:\s*[^;]*$/;
const TAILWIND_ARBITRARY = /\[[^\]]*$/;
const URL_BYTE = /^%[0-9A-Fa-f]{2}/;
const PERCENT_NEXT = /^\s*%/;

export interface FigureScan {
  flagged: string[];
  exemptCss: string[];
  convertedPercent: number;
  convertedGlucose: number;
}

interface AstNode {
  type: string;
  start: number;
  end: number;
  name?: string;
  [key: string]: unknown;
}

interface MarkupFacts {
  /** Where each expression that is rendered as text starts, in the file. */
  textExpressions: Set<number>;
  /** Ranges of attributes that carry CSS. */
  cssRanges: Array<[number, number]>;
  /** Text that follows an expression and starts with a percent sign, and whether it sits in CSS. */
  percentTexts: Array<{ start: number; end: number; css: boolean }>;
  /** Expressions a number input shows: its `value` and a field's `toDisplay`. */
  numberInputValues: Array<{ start: number; end: number }>;
}

const isAstNode = (value: unknown): value is AstNode =>
  typeof value === "object" && value !== null && typeof (value as AstNode).type === "string";

/** The text of an element whose only child is text, trimmed. */
function onlyText(element: AstNode): string | undefined {
  const fragment = element.fragment as { nodes?: AstNode[] } | undefined;
  const nodes = fragment?.nodes ?? [];
  return nodes.length === 1 && nodes[0].type === "Text" ? String(nodes[0].data).trim() : undefined;
}

function markupFacts(source: string): MarkupFacts {
  const facts: MarkupFacts = {
    textExpressions: new Set(),
    cssRanges: [],
    percentTexts: [],
    numberInputValues: [],
  };
  const inCss = (start: number) =>
    facts.cssRanges.some(([from, to]) => start >= from && start < to);

  const siblings = (list: unknown[], css: boolean): void => {
    list.forEach((item, index) => {
      if (!isAstNode(item)) return;
      if (item.type === "ExpressionTag") {
        const expression = item.expression as AstNode;
        facts.textExpressions.add(expression.start);
      }
      const previous = list[index - 1];
      const before = list
        .slice(0, index)
        .reverse()
        .find(
          (sibling) =>
            !(isAstNode(sibling) && sibling.type === "Text" && String(sibling.data).trim() === "")
        );
      if (
        item.type === "RegularElement" &&
        isAstNode(before) &&
        before.type === "ExpressionTag" &&
        onlyText(item) === "%"
      ) {
        facts.percentTexts.push({ start: item.start, end: item.end, css });
      }
      if (
        item.type === "Text" &&
        isAstNode(previous) &&
        previous.type === "ExpressionTag" &&
        PERCENT_NEXT.test(String(item.data))
      ) {
        facts.percentTexts.push({ start: item.start, end: item.end, css });
      }
    });
  };

  const visit = (value: unknown, css: boolean): void => {
    if (Array.isArray(value)) {
      siblings(value, css);
      value.forEach((item) => visit(item, css));
      return;
    }
    if (!isAstNode(value)) return;
    const isCssAttribute =
      (value.type === "Attribute" && CSS_ATTRIBUTES.has(String(value.name))) ||
      value.type === "StyleDirective" ||
      value.type === "ClassDirective";
    if (isCssAttribute) facts.cssRanges.push([value.start, value.end]);
    if (value.type === "Attribute" && value.name === "displayValue" && isAstNode(value.value)) {
      const tag = value.value as AstNode;
      if (tag.type === "ExpressionTag")
        facts.textExpressions.add((tag.expression as AstNode).start);
    }
    if (value.type === "RegularElement" || value.type === "Component") {
      const attributes = (value.attributes as AstNode[]) ?? [];
      const isNumber = attributes.some(
        (attribute) =>
          attribute.type === "Attribute" &&
          attribute.name === "type" &&
          Array.isArray(attribute.value) &&
          (attribute.value as AstNode[]).some((part) => part.data === "number")
      );
      attributes.forEach((attribute) => {
        const wanted =
          attribute.type === "Attribute" &&
          ((isNumber && attribute.name === "value") ||
            NUMBER_TEXT_PROPS.has(String(attribute.name)));
        const given = attribute.value as AstNode | AstNode[] | undefined;
        const tags = Array.isArray(given) ? given : [given];
        tags.forEach((tag) => {
          if (wanted && isAstNode(tag) && tag.type === "ExpressionTag") {
            const expression = tag.expression as AstNode;
            facts.numberInputValues.push({ start: expression.start, end: expression.end });
          }
        });
      });
    }
    Object.entries(value).forEach(([key, child]) => {
      if (key === "metadata") return;
      visit(child, css || isCssAttribute);
    });
  };

  visit(parse(source, { modern: true }).fragment, false);
  facts.percentTexts.forEach((entry) => {
    entry.css = entry.css || inCss(entry.start);
  });
  return facts;
}

/**
 * The outermost expression with the same value as `node`: through wrappers, `??`, `||` and ternary
 * branches.
 */
function outermost(node: ts.Node, stopAt?: ts.Node): ts.Node {
  let current = node;
  for (;;) {
    const { parent } = current;
    if (!parent || current === stopAt) return current;
    const wraps =
      ts.isParenthesizedExpression(parent) ||
      ts.isAsExpression(parent) ||
      ts.isSatisfiesExpression(parent) ||
      ts.isNonNullExpression(parent) ||
      (ts.isConditionalExpression(parent) && parent.condition !== current) ||
      (ts.isBinaryExpression(parent) &&
        [ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.BarBarToken].includes(
          parent.operatorToken.kind
        ));
    if (!wraps) return current;
    current = parent;
  }
}

const isTextual = (node: ts.Node): boolean =>
  ts.isStringLiteralLike(node) ||
  ts.isTemplateExpression(node) ||
  (ts.isCallExpression(node) &&
    ts.isIdentifier(node.expression) &&
    node.expression.text === "String");

/**
 * Whether `node` is one branch of a ternary, `??` or `||` whose other branch is text: a number is
 * never unioned with a placeholder.
 */
function isUnionedWithText(node: ts.Node): boolean {
  let current = node;
  for (;;) {
    const { parent } = current;
    if (!parent) return false;
    if (ts.isConditionalExpression(parent) && parent.condition !== current) {
      const other = parent.whenTrue === current ? parent.whenFalse : parent.whenTrue;
      if (isTextual(other)) return true;
    } else if (
      ts.isBinaryExpression(parent) &&
      [ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.BarBarToken].includes(
        parent.operatorToken.kind
      )
    ) {
      if (isTextual(parent.left === current ? parent.right : parent.left)) return true;
    } else if (
      !ts.isParenthesizedExpression(parent) &&
      !ts.isAsExpression(parent) &&
      !ts.isNonNullExpression(parent)
    ) {
      return false;
    }
    current = parent;
  }
}

function calleeName(call: ts.CallExpression): string | undefined {
  const callee = call.expression;
  if (ts.isIdentifier(callee)) return callee.text;
  if (ts.isPropertyAccessExpression(callee)) return callee.name.text;
  return undefined;
}

function propertyName(node: ts.Node): string | undefined {
  if (ts.isPropertyAssignment(node)) {
    return ts.isIdentifier(node.name) || ts.isStringLiteral(node.name) ? node.name.text : undefined;
  }
  if (ts.isBinaryExpression(node) && node.operatorToken.kind === ts.SyntaxKind.EqualsToken) {
    const left = node.left;
    if (ts.isPropertyAccessExpression(left)) return left.name.text;
    if (ts.isElementAccessExpression(left) && ts.isStringLiteralLike(left.argumentExpression)) {
      return left.argumentExpression.text;
    }
  }
  return undefined;
}

/**
 * Whether a string that holds an interpolated percent is CSS, a class or a URL, judged by where it
 * sits.
 */
function isCssPlace(node: ts.Node, headText: string, wholeText: string): boolean {
  if (CSS_FUNCTION.test(wholeText) || CSS_DECLARATION.test(headText)) return true;
  if (TAILWIND_ARBITRARY.test(headText)) return true;
  const place = outermost(node).parent;
  if (!place) return false;
  const name = propertyName(place);
  if (name && CSS_PROPERTIES.has(name)) return true;
  if (ts.isCallExpression(place)) {
    const callee = calleeName(place);
    if (callee === "setProperty" || callee === "setAttribute" || callee === "attr") return true;
    if (callee === "encodeURIComponent" || callee === "fetch") return true;
  }
  return false;
}

/** Whether an expression holds a string literal that starts with a percent sign. */
function holdsPercentLiteral(expression: ts.Node): boolean {
  if (ts.isStringLiteralLike(expression)) return PERCENT_NEXT.test(expression.text);
  return expression.getChildren().some(holdsPercentLiteral);
}

function templateTexts(literal: ts.TemplateExpression): { heads: string[]; whole: string } {
  const heads = [literal.head.text, ...literal.templateSpans.map((span) => span.literal.text)];
  return { heads, whole: heads.join("") };
}

export function scanFigures(fileName: string, source: string): FigureScan {
  const scan: FigureScan = { flagged: [], exemptCss: [], convertedPercent: 0, convertedGlucose: 0 };
  const isSvelte = fileName.endsWith(".svelte");
  const facts = isSvelte ? markupFacts(source) : undefined;
  const inCssRange = (start: number) =>
    facts?.cssRanges.some(([from, to]) => start >= from && start < to) ?? false;
  const lineAt = (position: number) => source.slice(0, position).split("\n").length;
  const record = (into: string[], text: string, position: number) =>
    into.push(`${lineAt(position)}: ${text.replace(/\s+/g, " ")}`);
  const flag = (text: string, position: number) => record(scan.flagged, text, position);
  const exempt = (text: string, position: number) => record(scan.exemptCss, text, position);

  const textTemplateRoots = new Set<number>();
  if (isSvelte) {
    svelteTemplateExpressions(source).forEach((expression) => {
      if (facts!.textExpressions.has(expression.start)) textTemplateRoots.add(expression.start);
    });
  }

  forEachCodeNode(codeRoots(fileName, source), (node, root) => {
    const at = root.origin + node.getStart(root.file);
    const describe = () => node.getText(root.file).slice(0, 120);

    if (ts.isCallExpression(node)) {
      const name = calleeName(node);
      if (name && PERCENT_FORMATTERS.has(name)) scan.convertedPercent += 1;
      if (name && GLUCOSE_TEXT_FORMATTERS.has(name)) scan.convertedGlucose += 1;
      if (name && GLUCOSE_NUMBERS.has(name) && ts.isIdentifier(node.expression)) {
        const top = outermost(node, root.node);
        const parent = top.parent;
        const inTemplate = parent !== undefined && ts.isTemplateSpan(parent);
        const inString =
          parent !== undefined &&
          ts.isCallExpression(parent) &&
          ts.isIdentifier(parent.expression) &&
          parent.expression.text === "String";
        const inMarkupText =
          isSvelte &&
          top === root.node &&
          textTemplateRoots.has(root.origin + top.getStart(root.file));
        const inNumberInput = facts?.numberInputValues.some(
          ({ start, end }) => at >= start && at < end
        );
        if (!inNumberInput && (inTemplate || inString || inMarkupText || isUnionedWithText(node)))
          flag(describe(), at);
      }
    }

    if (ts.isTemplateExpression(node)) {
      const { heads, whole } = templateTexts(node);
      const spans = node.templateSpans.flatMap((span, index) =>
        (PERCENT_NEXT.test(span.literal.text) && !URL_BYTE.test(span.literal.text.trimStart())) ||
        (index > 0 && heads[index] === "" && holdsPercentLiteral(span.expression))
          ? [heads.slice(0, index + 1).join("")]
          : []
      );
      if (spans.length > 0) {
        const inCss = inCssRange(at) || spans.every((head) => isCssPlace(node, head, whole));
        (inCss ? exempt : flag)(describe(), at);
      }
    }

    if (
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.PlusToken &&
      ts.isStringLiteralLike(node.right) &&
      PERCENT_NEXT.test(node.right.text) &&
      !URL_BYTE.test(node.right.text) &&
      !ts.isStringLiteralLike(node.left)
    ) {
      const inCss = inCssRange(at) || isCssPlace(node, "", node.right.text);
      (inCss ? exempt : flag)(describe(), at);
    }
  });

  facts?.numberInputValues.forEach(({ start, end }) => {
    const text = source.slice(start, end);
    const parsed = ts.createSourceFile("expression.ts", `(${text})`, ts.ScriptTarget.Latest, true);
    const visit = (node: ts.Node): void => {
      if (ts.isCallExpression(node)) {
        const name = calleeName(node);
        if (name && TEXT_FORMATTERS.has(name)) {
          flag(`${text.trim()} (number input)`, start);
          return;
        }
      }
      node.forEachChild(visit);
    };
    visit(parsed);
  });

  facts?.percentTexts.forEach((entry) => {
    const text = source.slice(entry.start, entry.end);
    (entry.css ? exempt : flag)(`${text.trim()} (markup)`, entry.start);
  });

  return scan;
}

const isNonTest = (file: string) => !/\.test\.|\.spec\.|\.generated\./.test(basename(file));

function sourceFilesOfPackages(): string[] {
  return SOURCE_ROOTS.flatMap((root) =>
    sourceFiles(root, {
      extensions: [".svelte", ".ts", ".js"],
      skip: ["dist", "build", "generated", "vendor", "test-utils"],
    }).filter(isNonTest)
  );
}

/** A site that cannot go through a formatter, by file and the text of the site, with the reason. */
const ALLOWLIST: ReadonlyArray<{ file: string; site: string; reason: string }> = [
  {
    file: "utils/metric-color-focus.ts",
    site: "scaleColor(value, scale)",
    reason: "A CSS gradient colour stop, joined into the gradient string below it.",
  },
];

describe("glucose values and percentages shown as text", () => {
  const scanned = () => {
    const root = SOURCE_ROOTS[0];
    const results = sourceFilesOfPackages().map((file) => {
      const name = relative(root, file).replace(/\\/g, "/");
      return { name, scan: scanFigures(file, readFileSync(file, "utf8")) };
    });
    return results;
  };

  it(
    "writes every one through a locale-aware formatter",
    () => {
      const results = scanned();
      const used = new Set<number>();
      const found = results.flatMap(({ name, scan }) =>
        scan.flagged.flatMap((site) => {
          const index = ALLOWLIST.findIndex(
            (entry) => name.endsWith(entry.file) && site.includes(entry.site)
          );
          if (index >= 0) {
            used.add(index);
            return [];
          }
          return [`${name}: ${site}`];
        })
      );
      expect(found).toEqual([]);

      const unused = ALLOWLIST.filter((_, index) => !used.has(index)).map(
        (entry) => `${entry.file}: ${entry.site}`
      );
      expect(unused, "allowlist entries that match nothing").toEqual([]);

      const total = (pick: (scan: FigureScan) => number) =>
        results.reduce((sum, { scan }) => sum + pick(scan), 0);
      expect(total((scan) => scan.convertedPercent)).toBeGreaterThan(20);
      expect(total((scan) => scan.convertedGlucose)).toBeGreaterThan(20);
      expect(total((scan) => scan.exemptCss.length)).toBeGreaterThan(20);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("flags an interpolated percent in text", () => {
    for (const [file, source] of [
      ["a.ts", "const t = `${x.toFixed(1)}% of the day`;"],
      ["a.ts", 'const t = x.toFixed(1) + "%";'],
      ["a.ts", "const t = `Pump battery ${p.value}%`;"],
      ["a.svelte", "<p>{coverage}% of the day</p>"],
      ["a.svelte", '<Row label="{coverage}%" />'],
      ["a.svelte", "<Row label={`${coverage}%`} />"],
      ["a.svelte", "<script>const t = `${x}%`;</script>"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toHaveLength(1);
    }
  });

  it("flags a percent sign written in a second placeholder or in an element of its own", () => {
    for (const [file, source] of [
      ["a.ts", 'const t = `${x}${"%"}`;'],
      ["a.ts", 'const t = `${x}${ok ? "%" : ""}`;'],
      ["a.svelte", "<p>{x}<span>%</span></p>"],
      ["a.svelte", '<p>{x}<span class="text-xs">%</span></p>'],
      ["a.svelte", "<p>{x} <span>%</span></p>"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toHaveLength(1);
    }
  });

  it("leaves a percent sign that follows no figure", () => {
    for (const [file, source] of [
      ["a.svelte", "<p><Input /><span>%</span></p>"],
      ["a.svelte", "<p>{x}<span>{sign}</span></p>"],
      ["a.ts", "const t = `${x}${unit}`;"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toEqual([]);
    }
  });

  it("flags a glucose number written into text", () => {
    for (const [file, source] of [
      ["a.svelte", "<p>{bg(value)}</p>"],
      ["a.svelte", "<p>{formatGlucoseValue(value, units)}</p>"],
      ["a.svelte", "<p>{bg(value) ?? '-'}</p>"],
      ["a.svelte", "<GlucoseValueIndicator displayValue={bg(value)} />"],
      ["a.svelte", '<p title="{bg(value)} high"></p>'],
      ["a.ts", "const t = `${bg(value)} mmol/L`;"],
      ["a.ts", "const t = String(bg(value));"],
      ["a.ts", 'const shown = value === null ? "-" : formatGlucoseValue(value, units);'],
      ["a.ts", 'const shown = value != null ? bg(value) : "?";'],
      ["a.ts", 'const shown = formatGlucoseValue(value, units) ?? "-";'],
      ["a.ts", "const shown = glucose ? bg(value) : String(Math.round(value));"],
      ["a.ts", "const t = String(glucoseValue(value, units));"],
      ["a.svelte", "<script>const t = `${bg(value)}`;</script>"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toHaveLength(1);
    }
  });

  it("flags a converted glucose number written into text", () => {
    for (const [file, source] of [
      ["a.svelte", "<p>{bgValue(value)}</p>"],
      ["a.ts", "const t = `${convertToDisplayUnits(value, units)} mmol/L`;"],
      ["a.ts", "const t = String(convertToDisplayUnits(value, units));"],
      ["a.ts", 'const t = value === null ? "-" : bgValue(value);'],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toHaveLength(1);
    }
  });

  it("flags a text formatter whose result a number input shows", () => {
    for (const [file, source] of [
      ["a.svelte", '<input type="number" value={bgText(value)} />'],
      ["a.svelte", '<input type="number" value={wholePercent(value)} />'],
      ["a.svelte", "<NumberField toDisplay={(v) => bgText(v)} />"],
      ["a.svelte", '<input type="number" value="{bgText(value)}" />'],
      ["a.svelte", "<NumberField toDisplay={(v) => String(bgText(v))} />"],
    ] as const) {
      const flagged = scanFigures(file, source).flagged;
      expect(
        flagged.some((entry) => entry.includes("number input")),
        source
      ).toBe(true);
    }
  });

  it("leaves a plain number in a number input", () => {
    for (const [file, source] of [
      ["a.svelte", '<input type="number" value={bg(value)} />'],
      ["a.svelte", '<input type="text" value={bgText(value)} />'],
      ["a.svelte", "<NumberField toDisplay={(v) => bg(v)} />"],
      ["a.svelte", "<NumberField toDisplay={(v) => String(bg(v))} />"],
    ] as const) {
      const flagged = scanFigures(file, source).flagged;
      expect(
        flagged.some((entry) => entry.includes("number input")),
        source
      ).toBe(false);
    }
  });

  it("flags each end of a range written into text", () => {
    expect(scanFigures("a.svelte", "<p>{bg(low)}–{bg(high)}</p>").flagged).toHaveLength(2);
  });

  it("leaves a glucose number that is used as a number", () => {
    for (const [file, source] of [
      ["a.svelte", "<input type=number value={bg(value)} />"],
      ["a.svelte", "<p>{bg(a) + bg(b)}</p>"],
      ["a.svelte", "<p>{bg(a) > 10 ? 'high' : 'low'}</p>"],
      ["a.ts", "const domain = [bg(low), bg(high)];"],
      ["a.ts", "const gap = bg(high) - bg(low);"],
      ["a.ts", "const t = `${bgText(value)} mmol/L`;"],
      ["a.svelte", "<p>{bgText(value)}</p>"],
    ] as const) {
      const scan = scanFigures(file, source);
      expect(scan.flagged, source).toEqual([]);
    }
  });

  it("leaves a percent in CSS", () => {
    for (const [file, source] of [
      ["a.svelte", '<div style="width: {x}%"></div>'],
      ["a.svelte", "<div style={`width: ${x}%`}></div>"],
      ["a.svelte", "<div style:width={`${x}%`}></div>"],
      ["a.svelte", '<div style:left="{x}%"></div>'],
      ["a.svelte", '<div class="h-[{x}%]"></div>'],
      ["a.svelte", '<rect width="{x}%" />'],
      ["a.svelte", "<div class:wide={x > 1}></div>"],
      ["a.ts", "const style = `width: ${x}%`;"],
      ["a.ts", "const background = `linear-gradient(${a} ${x}%, ${b} ${y}%)`;"],
      ["a.ts", "const s = { width: `${x}%`, left: `${y}%` };"],
      ["a.ts", "const s = `hsl(${h} 50% ${l}%)`;"],
      ["a.ts", 'el.style.width = x + "%";'],
      ["a.ts", "const url = `/search?q=${a}%2Fb`;"],
      ["a.ts", "const label = `100%`;"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toEqual([]);
    }
  });

  it("counts the CSS it leaves and the formatter calls it reads", () => {
    const css = scanFigures("a.ts", "const s = { width: `${x}%` };");
    expect(css.exemptCss).toHaveLength(1);
    const markup = scanFigures("a.svelte", '<div style="width: {x}%"></div>');
    expect(markup.exemptCss).toHaveLength(1);
    const formatted = scanFigures(
      "a.svelte",
      "<p>{wholePercent(x)} {onePlacePercent(y)} {bgText(z)}</p>"
    );
    expect(formatted.convertedPercent).toBe(2);
    expect(formatted.convertedGlucose).toBe(1);
  });

  it("does not count a figure written in a comment or a string", () => {
    for (const [file, source] of [
      ["a.ts", "// `${x}%` and String(bg(x))\nconst a = 1;"],
      ["a.ts", 'const note = "`${x}%`";'],
      ["a.svelte", "<!-- {x}% {bg(x)} -->\n<p>none</p>"],
    ] as const) {
      expect(scanFigures(file, source).flagged, source).toEqual([]);
    }
  });
});
