import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename, relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { directives, extractable } from "../test-utils/wuchale-extract";

/**
 * Wuchale reads `.svelte` and `.svelte.{js,ts}` files and the `+page` and
 * `+layout` modules. A sentence in any other `.ts` file is never extracted, so
 * every locale shows it in English. Text a person reads goes in a `.svelte.ts`
 * module next to its caller, as a function.
 *
 * A string counts as a sentence when wuchale would extract it (`extractable`)
 * and it holds at least two plain words (letters and hyphens, with trailing
 * punctuation; a placeholder is not one), or one capitalised word that ends in
 * a full stop, question mark or exclamation mark. A string behind a
 * `@wc-ignore` comment, in a file marked `@wc-ignore-file`, in a type position,
 * or passed to `console` or to an `Error` constructor (also when joined with
 * `+`) is not counted.
 *
 * The guard does not see a one-word label such as "Low" or "Deep": one word
 * cannot be told from an enum value.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

const LABEL_MODULES = "label and copy modules, move to .svelte.ts";
const SERVER_SENTENCES =
  "remote function or server route: SvelteKit fixes the file name, needs a design for translating server-sent sentences";
const OPEN_PR = "open PR edits this file";
const NOT_SHOWN =
  "text no person reads: test data, server logs and errors, configuration notes and identifiers";

/**
 * One entry per file: its reason and the number of sentences it holds. A
 * follow-up lowers the number as it moves copy, and deletes the entry at zero.
 */
const ALLOWED: Record<string, [reason: string, hits: number]> = {
  "lib/api/pills-processor.ts": [LABEL_MODULES, 1],
  "lib/api/predictions-messages.ts": [LABEL_MODULES, 1],
  "lib/api/ui-settings-messages.ts": [LABEL_MODULES, 1],
  "lib/audio/alarm-sounds.ts": [LABEL_MODULES, 16],
  "lib/clock-builder/types.ts": [LABEL_MODULES, 26],
  "lib/components/account/totp-errors.ts": [LABEL_MODULES, 8],
  "lib/components/admin/lockout-override.ts": [LABEL_MODULES, 1],
  "lib/components/auth/labels.ts": [LABEL_MODULES, 3],
  "lib/components/auth/passkey-errors.ts": [LABEL_MODULES, 9],
  "lib/components/members/data-categories.ts": [LABEL_MODULES, 16],
  "lib/components/patient/device-catalog.ts": [LABEL_MODULES, 4],
  "lib/components/patient/labels.ts": [LABEL_MODULES, 13],
  "lib/components/reports/custom/workspace/produced-specs.ts": [
    LABEL_MODULES,
    1,
  ],
  "lib/components/reports/score-card-status.ts": [LABEL_MODULES, 1],
  "lib/components/therapy-timeline/timeline-format.ts": [LABEL_MODULES, 1],
  "lib/components/tools/packing/packing-config.ts": [LABEL_MODULES, 6],
  "lib/config/connectorPropertyMeta.ts": [LABEL_MODULES, 133],
  "lib/constants/entry-categories.ts": [LABEL_MODULES, 3],
  "lib/constants/meal-times.ts": [LABEL_MODULES, 1],
  "lib/constants/nightscout-event-types.ts": [LABEL_MODULES, 18],
  "lib/constants/profile-icons.ts": [LABEL_MODULES, 22],
  "lib/utils/compatibility-match.ts": [LABEL_MODULES, 14],
  "lib/utils/connector-json-schema.ts": [LABEL_MODULES, 1],
  "lib/utils/data-source-display.ts": [LABEL_MODULES, 7],
  "lib/utils/missing-therapy-setting.ts": [LABEL_MODULES, 20],
  "lib/utils/notification-labels.ts": [LABEL_MODULES, 37],
  "lib/utils/platform-categories.ts": [LABEL_MODULES, 2],
  "lib/utils/uploader-labels.ts": [LABEL_MODULES, 13],
  "hooks.client.ts": [SERVER_SENTENCES, 1],
  "hooks.server.ts": [SERVER_SENTENCES, 3],
  "lib/api/clockfaces.remote.ts": [SERVER_SENTENCES, 2],
  "lib/api/goal-trajectory.remote.ts": [SERVER_SENTENCES, 2],
  "lib/api/guest.remote.ts": [SERVER_SENTENCES, 3],
  "lib/api/report-range.ts": [SERVER_SENTENCES, 1],
  "lib/api/report-template-run.remote.ts": [SERVER_SENTENCES, 3],
  "lib/api/shell-session.remote.ts": [SERVER_SENTENCES, 2],
  "lib/api/support.remote.ts": [SERVER_SENTENCES, 4],
  "lib/api/wrapped-links.remote.ts": [SERVER_SENTENCES, 8],
  "routes/(authenticated)/compatibility/data.remote.ts": [SERVER_SENTENCES, 3],
  "routes/(authenticated)/compatibility/test/data.remote.ts": [
    SERVER_SENTENCES,
    1,
  ],
  "routes/(authenticated)/oauth/oauth.remote.ts": [SERVER_SENTENCES, 11],
  "routes/(authenticated)/reports/day-in-review/data.remote.ts": [
    SERVER_SENTENCES,
    2,
  ],
  "routes/(authenticated)/reports/treatments/data.remote.ts": [
    SERVER_SENTENCES,
    3,
  ],
  "routes/(authenticated)/settings/current-tenant.remote.ts": [
    SERVER_SENTENCES,
    1,
  ],
  "routes/(authenticated)/settings/integrations/discord/discord.remote.ts": [
    SERVER_SENTENCES,
    2,
  ],
  "routes/(unauthenticated)/auth/auth.remote.ts": [SERVER_SENTENCES, 6],
  "routes/(unauthenticated)/auth/bot/bot.remote.ts": [SERVER_SENTENCES, 2],
  "routes/(unauthenticated)/auth/bot/discord/callback/+server.ts": [
    SERVER_SENTENCES,
    7,
  ],
  "routes/(unauthenticated)/auth/bot/discord/finalize/finalize.remote.ts": [
    SERVER_SENTENCES,
    4,
  ],
  "routes/api/otel/errors/+server.ts": [SERVER_SENTENCES, 2],
  "routes/api/v4/bot/dispatch/+server.ts": [SERVER_SENTENCES, 2],
  "lib/clock-builder/utils.ts": [OPEN_PR, 1],
  "lib/components/reports/custom/workspace/catalogue-source.ts": [OPEN_PR, 1],
  "lib/components/goals/goal-fixtures.ts": [NOT_SHOWN, 17],
  "lib/components/people/flag-rule-fixtures.ts": [NOT_SHOWN, 11],
  "lib/components/reports/goal-fixtures.ts": [NOT_SHOWN, 1],
  "lib/components/wrapped/slides/slide-payloads.fixtures.ts": [NOT_SHOWN, 4],
  "env.ts": [NOT_SHOWN, 1],
  "lib/server/bot/in-flight-deliveries.ts": [NOT_SHOWN, 1],
  "lib/server/bot/webhook.ts": [NOT_SHOWN, 2],
  "lib/server/report-image/pool.ts": [NOT_SHOWN, 1],
  "lib/server/report-image/report-image.fixtures.ts": [NOT_SHOWN, 61],
  "routes/(authenticated)/reports/custom/custom-report-fixtures.ts": [
    NOT_SHOWN,
    10,
  ],
  "routes/(authenticated)/reports/treatments/entry-request.ts": [NOT_SHOWN, 1],
  "routes/(wrapped-public)/robots.txt/+server.ts": [NOT_SHOWN, 1],
};

const WORD = /^\(?\p{L}[\p{L}'’-]+[.,;:!?)]*$/u;
const SENTENCE_WORD = /^\p{Lu}[\p{L}'’-]+[.!?]$/u;
const sentence = (text: string) => {
  const words = text
    .replaceAll("{0}", " ")
    .split(/\s+/)
    .filter((token) => WORD.test(token));
  return (
    words.length >= 2 || (words.length === 1 && SENTENCE_WORD.test(words[0]))
  );
};

function isDeveloperCall(literal: ts.Node): boolean {
  let node = literal;
  while (
    node.parent &&
    (ts.isParenthesizedExpression(node.parent) ||
      ts.isBinaryExpression(node.parent))
  ) {
    node = node.parent;
  }
  const parent = node.parent;
  if (
    parent &&
    ts.isCallExpression(parent) &&
    parent.arguments.includes(node as ts.Expression)
  ) {
    const callee = parent.expression;
    return (
      ts.isPropertyAccessExpression(callee) &&
      ts.isIdentifier(callee.expression) &&
      callee.expression.text === "console"
    );
  }
  if (
    parent &&
    ts.isNewExpression(parent) &&
    parent.arguments?.includes(node as ts.Expression)
  ) {
    return /Error$/.test(parent.expression.getText());
  }
  return false;
}

function sentences(source: string, fileName = "module.ts"): string[] {
  if (/@wc-ignore-file\b/.test(source)) return [];
  const file = ts.createSourceFile(
    fileName,
    source,
    ts.ScriptTarget.Latest,
    true
  );
  const found: string[] = [];

  const visit = (node: ts.Node): void => {
    if (
      ts.isTypeNode(node) ||
      ts.isImportDeclaration(node) ||
      ts.isExportDeclaration(node)
    )
      return;
    if (directives(node, file).includes("@wc-ignore")) return;

    let text: string | undefined;
    if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) {
      if (extractable(node.text, false) && sentence(node.text))
        text = node.text;
    } else if (ts.isTemplateExpression(node)) {
      const joined =
        node.head.text +
        node.templateSpans.map((span) => `{0}${span.literal.text}`).join("");
      if (extractable(joined, node.head.text === "") && sentence(joined))
        text = node.getText(file);
    }
    if (text !== undefined) {
      if (!isDeveloperCall(node)) found.push(text);
      return;
    }
    ts.forEachChild(node, visit);
  };

  visit(file);
  return found;
}

function plainTsFiles(): string[] {
  return sourceFiles(SRC, {
    extensions: [".ts"],
    skip: ["generated", "test-stubs", "test-utils"],
  }).filter(
    (path) =>
      !/\.test\.ts$|\.svelte\.ts$|\.d\.ts$|^\+(page|layout)/.test(
        basename(path)
      )
  );
}

const relativePath = (path: string) =>
  relative(SRC, path).replaceAll("\\", "/");

describe("sentences in plain .ts files", () => {
  const files = plainTsFiles();
  const counts = new Map(
    files.map((path) => [
      relativePath(path),
      sentences(readFileSync(path, "utf8"), path).length,
    ])
  );

  it(
    "holds exactly the sentences each file is listed with, and none in an unlisted file",
    () => {
      expect(
        files.some(
          (path) => relativePath(path) === "lib/components/alerts/types.ts"
        )
      ).toBe(true);
      const mismatched = [
        ...new Set([...counts.keys(), ...Object.keys(ALLOWED)]),
      ]
        .filter((path) => (counts.get(path) ?? 0) !== (ALLOWED[path]?.[1] ?? 0))
        .map(
          (path) =>
            `${path}: ${counts.get(path) ?? 0} found, ${ALLOWED[path]?.[1] ?? 0} listed`
        );
      expect(mismatched).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("recognises a sentence wuchale would skip", () => {
    for (const source of [
      `export const message = "Enter a whole number.";`,
      "export const message = `Enter ${count} items.`;",
      `export function f() { return "Choose a kind or remove the channel."; }`,
      `const labels = { info: "Time in range" };`,
      `throw makeError("Something went wrong here");`,
      `export const message = "Saved.";`,
      `log("Failed to " + "load settings now");`,
    ]) {
      expect(sentences(source), source).not.toEqual([]);
    }
  });

  it("leaves text that is not a sentence", () => {
    for (const source of [
      `export const COOKIE = "nocturne-prefs";`,
      `export const state = "firing";`,
      `export const CODE = "OK TO GO";`,
      `const url = "https://example.com/a b";`,
      `type Kind = "Enter a whole number";`,
      `console.error("Failed to load settings", err);`,
      `throw new Error("Failed to load settings");`,
      `// @wc-ignore\nconst names = "HbA1c and A1c";`,
      `// @wc-ignore-file\nexport const message = "Enter a whole number.";`,
      "export const message = `${count}`;",
      `console.error("Failed to load " + "settings now");`,
      `throw new Error(("Failed to load " + "settings now"));`,
      `export const label = "Medium";`,
      `export const label = "HbA1c.";`,
    ]) {
      expect(sentences(source), source).toEqual([]);
    }
  });
});
