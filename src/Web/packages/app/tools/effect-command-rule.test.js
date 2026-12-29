import { createRequire } from "node:module";
import { resolve } from "node:path";
import { RuleTester } from "eslint";
import { describe, it } from "vitest";
import { effectCommand } from "./effect-command-rule.js";

const rule = effectCommand.rules["no-tracked-command"];

// The Svelte parser is a dependency of the shared lint config, not of this package.
const fromConfig = createRequire(createRequire(import.meta.url).resolve("@nocturne/eslint-config"));
const svelteParser = createRequire(fromConfig.resolve("eslint-plugin-svelte"))(
  "svelte-eslint-parser"
);

RuleTester.describe = describe;
RuleTester.it = it;

const filename = resolve(import.meta.dirname, "fixtures/effect-command/page.svelte.js");
const component = resolve(import.meta.dirname, "fixtures/effect-command/Page.svelte");
const languageOptions = { ecmaVersion: 2022, sourceType: "module" };
const tracked = [{ messageId: "tracked" }];

const withImport = (code) => `import { save, load } from "./sample.remote";\n${code}`;
const safe = (name, code) => ({ name, filename, code: withImport(code) });
const flagged = (name, code) => ({ ...safe(name, code), errors: tracked });

new RuleTester({ languageOptions }).run("effect/no-tracked-command (script)", rule, {
  valid: [
    safe("untrack", "$effect(() => { void untrack(() => save(id)).then(show); });"),
    safe("untrack in $effect.pre", "$effect.pre(() => { untrack(() => save(id)); });"),
    safe("a query", "$effect(() => { load(id); });"),
    safe(
      "after an await",
      "$effect(() => { (async () => { await tick(); await save(id); })(); });"
    ),
    safe(
      "after an await in a condition",
      "$effect(() => { (async () => { if (await ready()) save(id); })(); });"
    ),
    safe("a then callback", "$effect(() => { load(id).then(() => save(id)); });"),
    safe("a catch callback", "$effect(() => { load(id).catch(() => save(id)); });"),
    safe("a timer", "$effect(() => { setTimeout(() => save(id), 100); });"),
    safe("the cleanup", "$effect(() => { open(id); return () => save(id); });"),
    safe("a listener", "$effect(() => { node.addEventListener('blur', () => save(id)); });"),
    safe("onMount", "onMount(() => { save(id); });"),
    safe("an event handler", "function onclick() { save(id); }"),
    safe("$effect.root", "$effect.root(() => { save(id); });"),
    safe("a local of the same name", "$effect(() => { const save = (x) => x; save(id); });"),
    safe("the command passed on", "$effect(() => { register(save); });"),
    {
      name: "a module that is not remote",
      filename,
      code: 'import { save } from "./store";\n$effect(() => { save(id); });',
    },
    {
      name: "a missing module called outside an effect",
      filename,
      code: 'import { save } from "./missing.remote";\nsave(id);',
    },
    // The limit the rule documents.
    safe("a helper", "const send = () => save(id);\n$effect(() => { send(); });"),
  ],
  invalid: [
    flagged("a direct call", "$effect(() => { save(id); });"),
    flagged("an expression body", "$effect(() => save(id));"),
    flagged("$effect.pre", "$effect.pre(() => { save(id); });"),
    flagged("a function expression", "$effect(function () { save(id); });"),
    flagged("a call with a then", "$effect(() => { save(id).then(show); });"),
    flagged("a call with updates", "$effect(() => { save(id).updates(load(id)); });"),
    flagged("an argument of untrack", "$effect(() => { untrack(save(id)); });"),
    flagged("an awaited call", "$effect(() => { (async () => { await save(id); })(); });"),
    flagged(
      "after an await in another branch",
      "$effect(() => { (async () => { if (a) await tick(); else save(id); })(); });"
    ),
    flagged(
      "after an await that may be skipped",
      "$effect(() => { (async () => { if (a) await tick(); save(id); })(); });"
    ),
    flagged(
      "after an await of another function",
      "$effect(() => { const later = async () => { await tick(); }; save(id); });"
    ),
    flagged("each item of a list", "$effect(() => { ids.forEach((id) => save(id)); });"),
    flagged(
      "a promise executor",
      "$effect(() => { new Promise((done) => save(id).then(done)); });"
    ),
    {
      name: "an alias",
      filename,
      code: 'import { save as send } from "./sample.remote.js";\n$effect(() => { send(id); });',
      errors: [{ messageId: "tracked", data: { name: "send" } }],
    },
    {
      name: "a namespace",
      filename,
      code: 'import * as remote from "./sample.remote";\n$effect(() => { remote.load(id); remote.save(id); });',
      errors: [{ messageId: "tracked", data: { name: "remote.save" } }],
    },
    {
      name: "a missing module",
      filename,
      code: 'import { save } from "./missing.remote";\n$effect(() => { save(id); });',
      errors: [{ messageId: "unresolved" }],
    },
  ],
});

new RuleTester({ languageOptions: { ...languageOptions, parser: svelteParser } }).run(
  "effect/no-tracked-command (component)",
  rule,
  {
    valid: [
      {
        filename: component,
        code: `<script>${withImport("$effect(() => { untrack(() => save(id)); });")}</script>\n<button onclick={() => save(id)}>Save</button>`,
      },
    ],
    invalid: [
      {
        filename: component,
        code: `<script>${withImport("$effect(() => { save(id); });")}</script>`,
        errors: tracked,
      },
      {
        name: "a path from #lib",
        filename: component,
        code: '<script>import { readSummary } from "#lib/api/summary-read.remote.js";\n$effect(() => { readSummary(id); });</script>',
        errors: tracked,
      },
    ],
  }
);
