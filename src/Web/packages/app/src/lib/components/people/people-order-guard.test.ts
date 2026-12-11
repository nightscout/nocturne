import { readFileSync } from "node:fs";
import { basename, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "../../test-utils/source-files";

const here = fileURLToPath(new URL(".", import.meta.url));
const src = join(here, "../../..");
const ROOTS = [here, join(src, "routes/(authenticated)/people")];

const ORDERING = ["sort", "toSorted", "reverse", "toReversed"];
const NARROWING = ["filter", "flatMap"];

/**
 * One call found in a source: the method, what it is called on and what it is given, both with the
 * layout removed.
 */
interface Call {
  method: string;
  receiver: string;
  predicate: string;
}

/** An allowed call: its receiver and its predicate. */
type Allowed = [receiver: string, predicate: string];

interface Entry {
  calls: Allowed[];
  reason: string;
}

/**
 * Every `.filter(` in the People page's sources, by file, with why it decides neither who is listed
 * nor their order. The API filters, searches and sorts; the page shows what it returns.
 */
const ALLOWED_FILTERS: Record<string, Entry> = {
  "lib/components/people/AttentionReasons.svelte": {
    calls: [
      ["(person.attention ?? []).filter(…).filter(…).map(…)", '(entry) => entry.phrase !== ""'],
      [
        "(person.attention ?? []).filter(…)",
        "(reason) => !(row && reason.kind === TenantOverviewAttentionKind.ActiveAlert)",
      ],
      [
        "(person.attention ?? [])",
        "(reason) => reason.kind !== TenantOverviewAttentionKind.FlagRule",
      ],
    ],
    reason:
      "parts one person's reasons into live reasons and flags, leaves out the alert a roster row shows as a mark, and drops a reason that has no phrase",
  },
  "lib/components/people/PeopleRuleStrip.svelte": {
    calls: [
      ["teams", "(team) => team.id"],
      ["ofTeams", "({query}) => !query.current"],
      ["chip.owners", "(owner) => owner.cannotCheckCount > 0"],
    ],
    reason: "the flag rules in effect and their owners, not people",
  },
  "lib/components/people/PeopleTabs.svelte": {
    calls: [["groups", "(group): group is StaffGroup & {id: string} => !!group.id"]],
    reason: "the groups that have a tab, not people",
  },
  "lib/components/people/flag-reasons.ts": {
    calls: [
      [
        "all.filter(…).map(…)",
        "({rule}) => !stated.some((fact) => fact.dataset === rule.dataset && fact.field === rule.field)",
      ],
      ["all", "(reason) => reason.kind === TenantOverviewAttentionKind.FlagRule && reason.rule"],
    ],
    reason:
      "flagReasons: the flags one person's row states, without those a live reason states already",
  },
  "lib/components/people/PeopleFilters.svelte": {
    calls: [
      ["THERAPY_TYPES", "(each) => each === type || therapyTypes.includes(each)"],
      ["therapyTypes", "(each) => each !== type"],
    ],
    reason: "the therapy types a filter being written names",
  },
  "lib/components/people/people-columns.ts": {
    calls: [["columns", "(column) => wide || !isWideOnly(column)"]],
    reason: "rowGrid: the table's columns that fit the layout, not people",
  },
  "lib/components/people/people-query.ts": {
    calls: [["filters", "(each) => encodeFilter(each) !== wanted"]],
    reason: "toggleFilter: the filters the API is asked to apply, without one, not people",
  },
  "lib/components/people/PeopleWall.svelte": {
    calls: [
      ["[...list.children]", "(card) => card.getBoundingClientRect().bottom <= floor"],
      ["people", "(person) => !band.includes(person)"],
      ["rest", "(person) => !shown.has(person)"],
    ],
    reason: "places the API's list on the screen: the columns and what does not fit",
  },
  "lib/components/people/PersonEntries.svelte": {
    calls: [
      [
        "(entries ?? [])",
        "(entry) => entry.kind === TenantPersonEntryKind.Bolus || entry.kind === TenantPersonEntryKind.Carbs",
      ],
    ],
    reason: "one person's entries, not the list of people",
  },
  "lib/components/people/wall-groups.ts": {
    calls: [
      [
        "[...(groups ?? []).filter((group) => group.id).map((group) => ({heading: {group}, people: others.filter((person) => person.firstGroupId === group.id)})), {heading: {group: null}, people: others.filter((person) => !person.firstGroupId)}]",
        "(run) => run.people.length > 0",
      ],
      ["(groups ?? [])", "(group) => group.id"],
      ["others", "(person) => person.firstGroupId === group.id"],
      ["others", "(person) => !person.firstGroupId"],
      [
        "[{heading: null, people: flagged}, ...(headed ? runs : [{heading: null, people: others}])]",
        "(section) => section.people.length > 0",
      ],
    ],
    reason:
      "puts the API's list under the group heading the API named for each person, in the API's order",
  },
  "lib/components/people/person.ts": {
    calls: [
      ["people", "isFlagged"],
      ["people", "(person) => !isFlagged(person)"],
    ],
    reason:
      "splitFlagged: the API's list into Flagged and the others by the reasons the API gave, each in the API's order",
  },
  "lib/components/people/wall-layout.ts": {
    calls: [["laid", "(column) => column.length > 0"]],
    reason: "drops empty wall columns",
  },
};

/**
 * Every `flatMap(` in the same sources, by file. A `flatMap` that returns `[]` for some items is a
 * filter, so each one is pinned with why it decides neither who is listed nor their order.
 */
const ALLOWED_FLAT_MAPS: Record<string, Entry> = {
  "lib/components/people/FlagRuleForm.svelte": {
    calls: [
      [
        "presets",
        "(preset) => {const presetFact = findFact(facts, preset.dataset, preset.field); return presetFact ? [{preset, fact: presetFact}] : [];}",
      ],
    ],
    reason: "the presets of the rule form, not people",
  },
  "lib/components/people/PeoplePage.svelte": {
    calls: [
      [
        "people",
        "(person) => person.tenantId && !reviewed.has(person.tenantId) ? [person.tenantId] : []",
      ],
    ],
    reason:
      "missingIds: the people the review read did not answer for, so that the review is read again",
  },
  "lib/components/people/PeopleRoster.svelte": {
    calls: [
      [
        '(review?.status === "ready" ? (review.response.people ?? []) : [])',
        "(entry) => entry.tenantId ? [[entry.tenantId, entry] as const] : []",
      ],
    ],
    reason: "indexes the review's entries by person, for each row's review cells",
  },
  "lib/components/people/PeopleFilters.svelte": {
    calls: [
      [
        "(views?.views ?? [])",
        "(summary) => summary.view.id ? [{summary, id: summary.view.id}] : []",
      ],
    ],
    reason: "the viewer's saved views the menu lists, in their order, not people",
  },
  "lib/components/people/PeopleViewsManager.svelte": {
    calls: [["views", "(summary) => (summary.view.id ? [summary.view.id] : [])"]],
    reason: "the ids of the viewer's views, in their order, for a move",
  },
  "lib/components/people/PeopleWall.svelte": {
    calls: [
      [
        "laid.flat(…)",
        '(slot) => slot.kind === "person" ? [{tenantId: slot.person.tenantId, slot}] : []',
      ],
      ["columns.flat(…)", '(slot) => (slot.kind === "person" ? [slot.person] : [])'],
    ],
    reason:
      "the wall's person slots, held as the same objects across polls, and the people they placed, to count what does not fit",
  },
  "lib/components/people/person-trace.ts": {
    calls: [
      [
        "(points ?? [])",
        "(point) => point.timestamp && point.mgdl != null ? [{mills: new Date(point.timestamp).getTime(), mgdl: point.mgdl}] : []",
      ],
    ],
    reason: "one person's readings, not the list of people",
  },
  "lib/components/people/flag-reasons.ts": {
    calls: [["all", "(reason) => (reason.kind ? (STATED_BY[reason.kind] ?? []) : [])"]],
    reason: "the live facts one person's fixed reasons state already",
  },
  "lib/components/people/people-columns.ts": {
    calls: [
      ["LENS_COLUMNS[lens]", "(column) => (columns.includes(column) ? [column] : [])"],
      [
        "LENS_COLUMNS[lens]",
        "(each) => (each === column ? shown : columns.includes(each)) ? [each] : []",
      ],
      ["Object.values(…)", "(column) => words.includes(kebab(column)) ? [column] : []"],
      ["columns", "(column) => columnSort(column, columns) ?? []"],
      [
        "headings",
        "({first, owns}) => owns.flatMap((column) => [{column, direction: first}, {column, direction: first === ASCENDING ? DESCENDING : ASCENDING}])",
      ],
      [
        "owns",
        "(column) => [{column, direction: first}, {column, direction: first === ASCENDING ? DESCENDING : ASCENDING}]",
      ],
    ],
    reason:
      "the table's columns a lens shows, switches or reads from the address, and the sorts their headings reach, not people",
  },
  "lib/components/people/people-query.ts": {
    calls: [
      [
        "rest",
        "(word) => {const type = enumOfKebab(TherapyType, word); return type ? [type] : [];}",
      ],
      ["text.split(…)", "(part) => decodeFilter(part) ?? []"],
    ],
    reason: "decodes the address's therapy types and filters, which the API applies",
  },
  "lib/components/people/review-lens.ts": {
    calls: [
      ["people", "(person) => (person.tenantId ? [[person.tenantId, person] as const] : [])"],
      [
        "(response.people ?? [])",
        "(entry) => {const person = entry.tenantId ? byTenant.get(entry.tenantId) : undefined; return person ? [person] : [];}",
      ],
      ["people", "(person) => (placed.has(person) ? [] : [person])"],
    ],
    reason: "inReviewOrder: the API's list in the order the API's review gave, every person kept",
  },
};

/** The source with its layout removed, so a reformat does not change it. */
function plain(text: string): string {
  return text
    .replace(/\s+/g, " ")
    .replace(/([([{]) /g, "$1")
    .replace(/ ([)\]}])/g, "$1")
    .replace(/,([)\]}])/g, "$1")
    .replace(/ \.(?=[\w$])/g, ".")
    .trim();
}

/**
 * What a call is made on: a chain of calls reads as its root and the methods called along it,
 * `rows.filter(…).map(…)`.
 */
function receiverOf(expression: ts.Expression, file: ts.SourceFile): string {
  const methods: string[] = [];
  let root = expression;
  while (ts.isCallExpression(root) && ts.isPropertyAccessExpression(root.expression)) {
    methods.unshift(`.${root.expression.name.text}(…)`);
    root = root.expression.expression;
  }
  return plain(root.getText(file)) + methods.join("");
}

/** The code of a source: a `.ts` file whole, a `.svelte` file as each of its script blocks. */
function codeOf(fileName: string, text: string): string[] {
  return fileName.endsWith(".svelte") ? scriptsOf(text).map((script) => script.code) : [text];
}

/** The module and instance scripts of a `.svelte` file, with where each lies in its text. */
function scriptsOf(text: string): { start: number; end: number; code: string }[] {
  const ast = parse(text, { modern: true });
  return [ast.module, ast.instance].flatMap((script) =>
    script
      ? [
          {
            start: script.start,
            end: script.end,
            code: text.slice(
              text.indexOf(">", script.attributes.at(-1)?.end ?? script.start) + 1,
              text.lastIndexOf("</script", script.end)
            ),
          },
        ]
      : []
  );
}

/** The calls of `methods` in a source, read from its syntax tree. */
function callsIn(fileName: string, text: string, methods: readonly string[]): Call[] {
  const calls: Call[] = [];
  for (const code of codeOf(fileName, text)) {
    const file = ts.createSourceFile("source.ts", code, ts.ScriptTarget.Latest, true);
    const visit = (node: ts.Node) => {
      if (
        ts.isCallExpression(node) &&
        ts.isPropertyAccessExpression(node.expression) &&
        methods.includes(node.expression.name.text)
      )
        calls.push({
          method: node.expression.name.text,
          receiver: receiverOf(node.expression.expression, file),
          predicate: plain(node.arguments.map((argument) => argument.getText(file)).join(", ")),
        });
      ts.forEachChild(node, visit);
    };
    visit(file);
  }
  return calls;
}

/**
 * What a `.svelte` file's markup, outside its scripts, calls of `methods`: expressions there are
 * not parsed.
 */
function markupCallsIn(fileName: string, text: string, methods: readonly string[]): string[] {
  if (!fileName.endsWith(".svelte")) return [];
  const markup = scriptsOf(text)
    .sort((a, b) => b.start - a.start)
    .reduce((rest, script) => rest.slice(0, script.start) + rest.slice(script.end), text);
  return [...markup.matchAll(new RegExp(`\\.(${methods.join("|")})\\(`, "g"))].map(
    (match) => match[0]
  );
}

const describeCall = (call: Call) => `${call.receiver}.${call.method}(${call.predicate})`;

interface Source {
  path: string;
  text: string;
}

const files: Source[] = ROOTS.flatMap((root) =>
  sourceFiles(root, {
    extensions: [".svelte", ".ts"],
    skip: ["__screenshots__"],
  }).filter((path) => !/\.test\.ts$|fixture/.test(basename(path)))
).map((path) => ({
  path: relative(src, path).replaceAll("\\", "/"),
  text: readFileSync(path, "utf8"),
}));

/** Every call of `methods` in the page's sources, by file, as the lines the guard compares. */
function found(
  methods: readonly string[],
  sources: readonly Source[] = files
): Record<string, string[]> {
  return Object.fromEntries(
    sources.flatMap((file) => {
      const calls = [
        ...callsIn(file.path, file.text, methods).map(describeCall),
        ...markupCallsIn(file.path, file.text, methods).map((call) => `markup ${call}`),
      ];
      return calls.length > 0 ? [[file.path, calls.sort()]] : [];
    })
  );
}

/** What an allowlist names: for each file, its calls as the lines the guard compares. */
function allowedCalls(method: string, allowed: Record<string, Entry>): Record<string, string[]> {
  return Object.fromEntries(
    Object.entries(allowed).map(([path, entry]) => [
      path,
      entry.calls.map(([receiver, predicate]) => `${receiver}.${method}(${predicate})`).sort(),
    ])
  );
}

describe("the People page leaves who is listed, and their order, to the API", () => {
  it("reads the page's sources", () => {
    expect(files.map((file) => file.path)).toContain("lib/components/people/PeoplePage.svelte");
    expect(files.map((file) => file.path)).toContain("lib/components/people/PeopleWall.svelte");
  });

  it("sorts nothing", () => {
    expect(found(ORDERING)).toEqual({});
  });

  it("filters only where the reason above says why it decides neither", () => {
    expect(found(["filter"])).toEqual(allowedCalls("filter", ALLOWED_FILTERS));
  });

  it("flat-maps only where the reason above says why it decides neither", () => {
    expect(found(["flatMap"])).toEqual(allowedCalls("flatMap", ALLOWED_FLAT_MAPS));
  });
});

describe("the guard compares the page's calls with its allowlist both ways", () => {
  const allowed = allowedCalls("filter", ALLOWED_FILTERS);

  it("reports a call in a script that the allowlist does not name, by its file", () => {
    const extra = {
      path: "lib/components/people/Extra.svelte",
      text: '<script lang="ts">const a = rows.filter(isFlagged);</script>',
    };

    expect(found(["filter"], [...files, extra])).toEqual({
      ...allowed,
      [extra.path]: ["rows.filter(isFlagged)"],
    });
  });

  it("reports a call in markup that the allowlist does not name, by its file", () => {
    const extra = {
      path: "lib/components/people/Extra.svelte",
      text: "{#each rows.filter(isFlagged) as row}{row}{/each}",
    };

    expect(found(["filter"], [...files, extra])).toEqual({
      ...allowed,
      [extra.path]: ["markup .filter("],
    });
  });

  it("reports an allowed call that its file no longer makes as stale", () => {
    const [path] = Object.keys(allowed);
    const without = files.map((file) => (file.path === path ? { ...file, text: "" } : file));

    expect(found(["filter"], without)).not.toEqual(allowed);
    expect(Object.keys(found(["filter"], without))).not.toContain(path);
  });
});

describe("the guard reads calls from the syntax, not from the lines", () => {
  const compact = `<script lang="ts">
  const shown = people.filter((person) => !band.includes(person)).map((person) => person.name);
</script>`;

  const wrapped = `<script lang="ts">
  const shown = people
    .filter(
      (person) =>
        !band.includes(person),
    )
    .map((person) => person.name);
</script>`;

  const FILTER = {
    method: "filter",
    receiver: "people",
    predicate: "(person) => !band.includes(person)",
  };

  it("finds a call by its receiver and predicate wherever the formatter wraps it", () => {
    expect(callsIn("Page.svelte", compact, NARROWING)).toEqual([FILTER]);
    expect(callsIn("Page.svelte", wrapped, NARROWING)).toEqual([FILTER]);
  });

  it("reports a changed predicate as another call", () => {
    const changed = wrapped.replace("!band.includes(person)", "band.includes(person)");

    expect(callsIn("Page.svelte", changed, NARROWING)).toEqual([
      { ...FILTER, predicate: "(person) => band.includes(person)" },
    ]);
  });

  it("reports a changed receiver as another call", () => {
    const changed = wrapped.replace("people\n", "everyone\n");

    expect(callsIn("Page.svelte", changed, NARROWING)).toEqual([
      { ...FILTER, receiver: "everyone" },
    ]);
  });

  it("reads a chain of calls as its root and the methods along it", () => {
    const chained = "const rows = people.filter(isFlagged).map(label).flatMap((each) => [each]);";

    expect(callsIn("rows.ts", chained, NARROWING)).toEqual([
      {
        method: "flatMap",
        receiver: "people.filter(…).map(…)",
        predicate: "(each) => [each]",
      },
      { method: "filter", receiver: "people", predicate: "isFlagged" },
    ]);
  });

  it("finds each call that orders a list, optional access included", () => {
    const ordering = "a.sort(); b.toSorted(byName); c?.reverse(); d.toReversed();";

    expect(callsIn("order.ts", ordering, ORDERING).map((call) => call.method)).toEqual([
      "sort",
      "toSorted",
      "reverse",
      "toReversed",
    ]);
  });

  it("does not read a call in a comment or a string as a call", () => {
    const text = '// people.filter(x)\nconst note = "people.sort()";';

    expect(callsIn("note.ts", text, [...NARROWING, ...ORDERING])).toEqual([]);
  });

  it("names a call in the markup of a Svelte file, which it does not parse", () => {
    const markup = `<script lang="ts">let shown = $state([]);</script>
{#each people.filter((person) => person.id) as person}{person.name}{/each}`;

    expect(markupCallsIn("Page.svelte", markup, NARROWING)).toEqual([".filter("]);
    expect(markupCallsIn("page.ts", markup, NARROWING)).toEqual([]);
  });

  it("reads a script block whose attribute holds a greater-than sign", () => {
    const text = `<script lang="ts" generics="T extends Map<K, V>">
  const shown = rows.filter((row) => row.ok);
</script>
{#each rows.filter(isFlagged) as row}{row}{/each}`;

    expect(callsIn("Page.svelte", text, NARROWING)).toEqual([
      { method: "filter", receiver: "rows", predicate: "(row) => row.ok" },
    ]);
    expect(markupCallsIn("Page.svelte", text, NARROWING)).toEqual([".filter("]);
  });

  it("reads the script blocks of a Svelte file, the module script as well", () => {
    const text = `<script module lang="ts">export const a = rows.sort();</script>
<script lang="ts">const b = rows.filter(isFlagged);</script>`;

    expect(callsIn("Page.svelte", text, [...NARROWING, ...ORDERING]).map(describeCall)).toEqual([
      "rows.sort()",
      "rows.filter(isFlagged)",
    ]);
  });
});
