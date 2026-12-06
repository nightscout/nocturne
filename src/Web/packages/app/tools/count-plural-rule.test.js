import { createRequire } from "node:module";
import { RuleTester } from "eslint";
import { describe, it } from "vitest";
import { countPlural } from "./count-plural-rule.js";

const rule = countPlural.rules["no-count-guard"];

// The Svelte parser is a dependency of the shared lint config, not of this package.
const fromConfig = createRequire(
  createRequire(import.meta.url).resolve("@nocturne/eslint-config")
);
const svelteParser = createRequire(fromConfig.resolve("eslint-plugin-svelte"))(
  "svelte-eslint-parser"
);

RuleTester.describe = describe;
RuleTester.it = it;

const options = {
  languageOptions: { ecmaVersion: 2022, sourceType: "module" },
};
const svelte = { languageOptions: { parser: svelteParser } };
const guard = [{ messageId: "guard" }];
const block = [{ messageId: "block" }];
const forms = [{ messageId: "forms" }];

new RuleTester(options).run("count/no-count-guard (script)", rule, {
  valid: [
    'const t = plural(n, ["# meal", "# meals"]);',
    "const x = n === 1 ? a : b;",
    'const x = n > 1 ? "s" : "";',
    'const x = i % 2 === 1 ? "odd" : "even";',
    'const x = 1 % 2 === 1 ? "odd" : "even";',
    'const t = `Deleted ${plural(n, ["# record", "# records"])} from ${name}`;',
  ],
  invalid: [
    { code: 'const t = n === 1 ? "meal" : "meals";', errors: guard },
    { code: 'const t = n !== 1 ? "meals" : "meal";', errors: guard },
    { code: 'const t = n == 1 ? "meal" : "meals";', errors: guard },
    { code: 'const t = n != 1 ? "meals" : "meal";', errors: guard },
    { code: 'const t = 1 === n ? "meal" : "meals";', errors: guard },
    { code: "const t = n === 1 ? `${n} meal` : `${n} meals`;", errors: guard },
    { code: 'const t = n + (n === 1 ? "" : "s");', errors: guard },
    {
      code: "const t = plural(n, [`# of ${k} meal`, `# of ${k} meals`]);",
      errors: forms,
    },
    { code: 'const t = plural(n, ["# meal", `# meals`]);', errors: forms },
    { code: 'const t = plural(n, ["# meal", suffix]);', errors: forms },
    { code: 'const t = plural(n, ["# meal", ...rest]);', errors: forms },
    { code: "const t = plural(n, forms);", errors: forms },
  ],
});

new RuleTester({ ...options, ...svelte }).run(
  "count/no-count-guard (markup)",
  rule,
  {
    valid: [
      "<p>{plural(n, ['# meal', '# meals'])}</p>",
      "{#if n === 1}Only the one.{:else}Several.{/if}",
      "{#if n === 1}<b>Only</b> the one.{:else}Several.{/if}",
      "{#if n > 1}1 meal{/if}",
      "{#if i % 2 === 1}1 meal{/if}",
      "{#if n === 1}{name}{:else}{n} meals{/if}",
    ],
    invalid: [
      { code: "{#if n === 1}1 record{:else}{n} records{/if}", errors: block },
      { code: "{#if n == 1}1 record{:else}{n} records{/if}", errors: block },
      { code: "{#if 1 === n}1 record{:else}{n} records{/if}", errors: block },
      { code: "{#if n !== 1}{n} records{:else}1 record{/if}", errors: block },
      {
        code: "{#if n === 1}<span>1 page read</span>{:else if n > 1}<span>{n} pages read</span>{/if}",
        errors: block,
      },
      { code: "<p>{n === 1 ? 'meal' : 'meals'}</p>", errors: guard },
      {
        code: "<p>{plural(n, [`# of ${k} meal`, `# of ${k} meals`])}</p>",
        errors: forms,
      },
    ],
  }
);
