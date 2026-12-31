import { createRequire } from "node:module";
import { resolve } from "node:path";
import { RuleTester } from "eslint";
import { describe, it } from "vitest";
import { heldQuery } from "./held-query-rule.js";

const rule = heldQuery.rules["no-unheld-query"];

// The parsers are dependencies of the shared lint config, not of this package.
const fromConfig = createRequire(createRequire(import.meta.url).resolve("@nocturne/eslint-config"));
const svelteParser = createRequire(fromConfig.resolve("eslint-plugin-svelte"))(
  "svelte-eslint-parser"
);

RuleTester.describe = describe;
RuleTester.it = it;

const languageOptions = { ecmaVersion: 2022, sourceType: "module" };
const errors = [{ messageId: "unheld" }];
const withImport = (code) => `import { load, other } from "#lib/api/sample.remote.js";\n${code}`;
const safe = (name, code) => ({ name, code: withImport(code) });
const flagged = (name, code) => ({ ...safe(name, code), errors });

new RuleTester({ languageOptions }).run("query/no-unheld-query (script)", rule, {
  valid: [
    safe("held", "const a = $derived(held(load(id)).current);"),
    safe(
      "held in a local",
      "const a = $derived.by(() => { const q = held(load(id)); return q.current; });"
    ),
    safe("a variable of the component", "const q = load(id); const a = $derived(q.current);"),
    safe(
      "a derived of its own",
      "const q = $derived(on ? load(id) : null); const a = $derived(q?.current);"
    ),
    safe(
      "a local a closure keeps",
      "function use() { const q = load(id); return { get a() { return q.current; } }; }"
    ),
    safe(
      "a local the function returns",
      "function use() { const q = load(id); if (q.current) show(); return q; }"
    ),
    safe(
      "a local that is awaited",
      "async function save() { const q = load(id); await q; show(q.current); }"
    ),
    safe("a local that nobody reads", "function again() { const q = load(id); q.refresh(); }"),
    safe(
      "a local a later callback reads",
      "function use() { const q = load(id); onMount(() => show(q.current)); }"
    ),
    safe(
      "a local passed on",
      "const a = $derived.by(() => { const q = load(id); return keep(q) && q.current; });"
    ),
    safe("a query taken apart for its methods", "const { refresh } = load(id);"),
    safe("an empty pattern", "function use() { const [] = load(id); }"),
    // The limits the rule documents.
    safe("a query of a helper", "const get = () => load(id);\nconst a = $derived(get().current);"),
    safe(
      "a later assignment",
      "const a = $derived.by(() => { let q; q = load(id); return q.current; });"
    ),
    safe("a query in an array", "const a = $derived([load(1), load(2)].map((q) => q.current));"),
    safe("a refresh", "load(id).refresh();"),
    safe("a then", "load(id).then(show);"),
    safe("the condition of a choice", "const a = (load(id) ? b : c).current;"),
    safe("a query passed on", "const a = $derived(use(load(id)).current);"),
    safe("a computed read", "const a = load(id)[current];"),
    safe(
      "a local of the same name",
      "const a = $derived.by(() => { const load = (x) => x; return load(id).current; });"
    ),
    {
      name: "a module that is not remote",
      code: 'import { load } from "./store.js";\nload(id).current;',
    },
  ],
  invalid: [
    ...["current", "error", "loading", "ready"].map((read) =>
      flagged(`.${read} in a derived`, `const a = $derived(load(id).${read});`)
    ),
    flagged("an optional read", "const a = $derived((on ? load(id) : null)?.current?.name);"),
    flagged("the other branch", "const a = $derived((on ? null : load(id))?.current);"),
    flagged("a fallback", "const a = $derived((kept ?? load(id)).current);"),
    flagged("a read in a function", "function name() { return load(id).current?.name; }"),
    flagged(
      "a local of a derived",
      "const a = $derived.by(() => { const q = load(id); return q.current; });"
    ),
    flagged(
      "a local of an effect",
      "$effect(() => { const q = load(id); if (q.loading) return; show(q.current); });"
    ),
    flagged(
      "a local that may be null",
      "const a = $derived.by(() => { const q = on ? load(id) : null; return q?.current; });"
    ),
    flagged(
      "a local behind a guard",
      "const a = $derived.by(() => { const q = on ? load(id) : null; if (!q) return null; return q.current; });"
    ),
    flagged(
      "a local behind a comparison",
      "const a = $derived.by(() => { const q = load(id); return q === null ? 0 : q && q.current; });"
    ),
    flagged(
      "a local read in a callback that runs at once",
      "const a = $derived.by(() => { const q = load(id); return ids.map((id) => q.current?.[id]); });"
    ),
    flagged("a query taken apart", "const { current: a, loading } = load(id);"),
    flagged(
      "a local of a callback that runs at once",
      "const a = $derived(ids.map((id) => { const q = load(id); return q.current; }));"
    ),
    flagged("a query taken apart by a quoted name", 'const { "current": a } = load(id);'),
    flagged("a read by a literal name", 'const a = $derived(load(id)["current"]);'),
    flagged("a callback", "const a = $derived(ids.map((id) => load(id).current));"),
    {
      name: "a namespace",
      code: 'import * as remote from "./sample.remote";\nconst a = $derived(remote.load(id).current);',
      errors,
    },
    {
      ...flagged("two queries", "const a = $derived(load(id).current ?? other(id).current);"),
      errors: [...errors, ...errors],
    },
  ],
});

new RuleTester({ languageOptions: { ...languageOptions, parser: svelteParser } }).run(
  "query/no-unheld-query (component)",
  rule,
  {
    valid: [
      {
        name: "a constant of a block",
        filename: resolve("Page.svelte"),
        code: `<script>\n${withImport("")}</script>\n{#if on}{@const q = load(id)}{q.current}{/if}`,
      },
    ],
    invalid: [
      {
        name: "the markup",
        filename: resolve("Page.svelte"),
        code: `<script>\n${withImport("")}</script>\n<p>{load(id).current}</p>`,
        errors,
      },
    ],
  }
);
