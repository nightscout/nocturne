import { describe, it, expect } from "vitest";
import { existsSync, readFileSync } from "node:fs";
import { basename, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { sentencePartFinder } from "../test-utils/sentence-parts";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A lower-case text put into a sentence stays English in every language: see `sentencePartFinder`
 * for what counts and what it does not see. Write a whole sentence for each case, or put the text
 * after a colon, where it starts with a capital. A missing name gets its own sentence. A phrase
 * that stands alone, in its own element, takes a `@wc-include` comment, and a text that is the same
 * in every language takes `@wc-ignore`.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

/** Files another pull request corrects. An entry fails once its file has no such text left. */
const OPEN_PR = ["routes/(authenticated)/settings/profile/+page.svelte"];

const relativePath = (path: string) => relative(SRC, path).replaceAll("\\", "/");

/** The texts found in the first of some made-up files, each named by its path under `src`. */
function found(files: Record<string, string>): string[] {
  const sources = new Map(Object.entries(files).map(([path, text]) => [join(SRC, path), text]));
  const [first] = sources.keys();
  return sentencePartFinder((path) => sources.get(path), SRC)(first).map(({ text }) => text);
}

const inMarkup = (source: string) => found({ "lib/a.svelte": source });
const inModule = (source: string) => found({ "lib/a.svelte.ts": source });

describe("lower-case text put into a sentence", () => {
  it(
    "is nowhere in the app",
    () => {
      const files = sourceFiles(SRC, {
        extensions: [".svelte", ".ts"],
        skip: ["generated", "test-stubs", "test-utils", "test-fixtures"],
      }).filter(
        (path) =>
          !/\.(?:test|spec)\.|test-harness|test-stub|\.d\.ts$/.test(basename(path)) &&
          !OPEN_PR.includes(relativePath(path))
      );
      expect(files.length).toBeGreaterThan(1000);

      const partsOf = sentencePartFinder(
        (path) => (existsSync(path) ? readFileSync(path, "utf8") : undefined),
        SRC
      );
      const offences = new Set(
        files
          .flatMap(partsOf)
          .map(({ path, line, text }) => `${relativePath(path)}:${line}: ${text}`)
      );

      expect([...offences]).toEqual([]);
      const corrected = OPEN_PR.filter((path) => partsOf(join(SRC, path)).length === 0);
      expect(corrected, "remove these from OPEN_PR").toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it.each([
    [`<p>Remove {name ?? "this member"} from the site?</p>`, "this member"],
    [`<p>Sign in for {name || "your account"}.</p>`, "your account"],
    [`<p>You have access to <strong>{name ?? "this site"}</strong>.</p>`, "this site"],
    [`<button aria-label="Remove {name ?? 'food'}"></button>`, "food"],
    ["<button aria-label={`Revoke ${name ?? 'with no label'}`}></button>", "with no label"],
    [`<p>{#if name}Hello{/if} from {name ?? "someone"}</p>`, "someone"],
    [
      `<script>const other = $derived(open ? name : "the saved report");</script><p>Only {other}.</p>`,
      "the saved report",
    ],
    [`<script>let { name = "tracker" } = $props();</script><p>Complete {name}</p>`, "tracker"],
    [
      `<script>let { name = $bindable("tracker") } = $props();</script><p>Complete {name}</p>`,
      "tracker",
    ],
    [`{@const other = name ?? "the saved report"}<p>Only {other} is left.</p>`, "the saved report"],
    [
      "<script>function when(t) { return `today at ${t}`; }</script><p>Last completed {when(time)}</p>",
      "today at {0}",
    ],
  ])("is found in markup: %s", (source, text) => {
    expect(inMarkup(source)).toEqual([text]);
  });

  it.each([
    ["const f = (n) => `Focus ${n === 0 ? 'minimum' : 'maximum'}`;", ["minimum", "maximum"]],
    ["const f = (n) => `${n} came after ${cause(n)}.`; const cause = () => 'a dose';", ["a dose"]],
    ["const NAMES = { a: 'a mug' }; const f = (k) => `That fills ${NAMES[k]}.`;", ["a mug"]],
    [
      "function route() { return { from: 'x y', phrase: 'a marathon' }; } const f = () => `More than ${route().phrase}.`;",
      ["a marathon"],
    ],
    ["const f = (name = 'tracker') => `Complete ${name}`;", ["tracker"]],
    ["const f = (a, b) => `Very low ${a}, ` + `in range ${b}`;", ["in range {0}"]],
    [
      "function f(m) { const at = `at ${m ? 'lunch' : 'dinner'} time`; return `It occurred ${at}.`; }",
      ["at {0} time", "lunch", "dinner"],
    ],
  ])("is found in a module: %s", (source, texts) => {
    expect(inModule(source)).toEqual(texts);
  });

  it.each(["./names.svelte.js", "./names.svelte", "#lib/names.svelte.js"])(
    "is found in a module imported as %s",
    (specifier) => {
      expect(
        found({
          "lib/a.svelte": `<script>import { vessel as name } from "${specifier}";</script><p>That fills {name(id)}.</p>`,
          "lib/names.svelte.ts": `export function vessel(id) { return id ? "a mug" : "a kettle"; }`,
        })
      ).toEqual(["a mug", "a kettle"]);
    }
  );

  it.each([
    `<p>{#if name}Remove {name}?{:else}Remove this member?{/if}</p>`,
    `<p>Status: {ok ? "Met" : "Not met"}</p>`,
    `<p class="text {ok ? 'muted' : 'primary'}">Text</p>`,
    `<p>Text <Icon class={ok ? "text-success" : "text-muted"} /></p>`,
    `<p>{ok ? "on" : "off"}</p>`,
    `<p>Per 100 {unit ?? "g"}</p>`,
    `<p>Install <code>{host ?? "nocturne.example.com"}</code></p>`,
    `<p>Open {name ?? /* @wc-ignore */ "docker"}</p>`,
    `<p>{ok === "firing" ? "Alarm" : "Quiet"} since {time}</p>`,
  ])("leaves markup without one: %s", (source) => {
    expect(inMarkup(source)).toEqual([]);
  });

  it.each([
    "const f = (n) => `Up ${plural(n, ['# point', '# points'])}`;",
    "const KEY = 'sidebar:state'; const f = () => `Cookie ${KEY}`;",
    "const f = (w) => { // @wc-include\n return `Reads ${w ? 'heart rate' : 'steps'}`; };",
    "const f = () => { const word = 'a dose'; return word; }; const g = (word) => `After ${word}`;",
    "const item = { slug: 'alerts', title: 'Alerts' }; const f = () => `Open ${item.title}`;",
    "const f = (kind) => { throw new Error(`Cannot read ${kind ?? 'nothing'}`); };",
    "const f = (kind) => console.warn(`Cannot read ` + (kind ?? 'nothing'));",
    "const f = (ok) => `gap-2 ${ok ? 'flex' : 'grid'}`;",
  ])("leaves a module without one: %s", (source) => {
    expect(inModule(source)).toEqual([]);
  });
});
