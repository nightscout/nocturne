#!/usr/bin/env node --experimental-strip-types

// Lints every user-facing source string against the Vale rules in
// .vale/styles/Nocturne. Vale cannot parse .svelte or .po, so the strings that
// wuchale extracted into locales/en.po go to a .uicopy file, one per paragraph,
// and each alert maps back to the components that use the string.
//
//   pnpm run lint:copy                       every alert, grouped by rule
//   pnpm run lint:copy --min=error           blocking alerts only
//   pnpm run lint:copy --rule=Nocturne.Terms one rule
//   pnpm run lint:copy --json                machine-readable
//   pnpm run lint:copy --gate-docs           docs-page errors fail the run too
//
// The portal docs pages (.svx) are Markdown, so Vale reads them directly. Their
// findings print after the strings and fail the run only with --gate-docs. So
// does an inline Vale control that stops linting without a reason comment
// or is never started again.
//
// It also fails when a file compares a value against a literal that the catalog
// holds as a string for that same file.

import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { findTranslatedComparisons } from "./comparedLiterals.ts";
import { lintDocsProse } from "./docsProse.ts";
import { findControlProblems } from "./inlineControls.ts";
import {
  levels,
  runVale,
  ValeError,
  type Level,
  type ValeAlert,
} from "./valeRunner.ts";

const here = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(here, "../../../..");
const appDir = path.resolve(here, "../../packages/app");
const portal = path.resolve(here, "../../packages/portal/src");
// The second one has the parts of a page that a page shares with the setup guide.
const docsDirs = ["content/docs", "lib/components/docs"].map((dir) =>
  path.join(portal, dir),
);
const catalogPath = path.resolve(here, "../../locales/en.po");
const exceptionsPath = path.join(here, "exceptions.txt");

interface Entry {
  msgid: string;
  references: string[];
}

interface Finding {
  rule: string;
  severity: Level;
  message: string;
  match: string;
  msgid: string;
  references: string[];
}

const args = process.argv.slice(2);
const flag = (name: string) =>
  args.find((a) => a.startsWith(`--${name}=`))?.split("=")[1];
const minLevel = (flag("min") ?? "suggestion") as Level;
const onlyRule = flag("rule");
const asJson = args.includes("--json");
const gateDocs = args.includes("--gate-docs");

function unquote(line: string): string {
  return JSON.parse(line.slice(line.indexOf('"')));
}

/** Reads msgid and msgid_plural strings with their `#:` source references. */
function readCatalog(file: string): Entry[] {
  const entries: Entry[] = [];
  let references: string[] = [];
  let current: string[] | null = null;
  const flush = () => {
    if (current === null) return;
    const text = current.join("");
    if (text !== "") entries.push({ msgid: text, references });
    current = null;
  };

  for (const raw of fs.readFileSync(file, "utf8").split(/\r?\n/)) {
    const line = raw.trim();
    if (line.startsWith("#:")) {
      references.push(line.slice(2).trim());
    } else if (line.startsWith("msgid ") || line.startsWith("msgid_plural ")) {
      flush();
      current = [unquote(line)];
    } else if (line.startsWith('"') && current !== null) {
      current.push(unquote(line));
    } else if (line.startsWith("msgstr")) {
      flush();
      references = [];
    } else if (line === "") {
      flush();
      references = [];
    }
  }
  flush();
  return entries;
}

/**
 * Wuchale writes `{0}` for an interpolation and `<0>`, `</0>`, `<0/>` for a
 * nested element. A placeholder or a self-closing element (a name, an icon)
 * reads as one word, the way rule 8.6 counts an identifier. A tag that wraps
 * text carries no words of its own.
 */
function toProse(msgid: string): string {
  return msgid
    .replace(/<\d+\/>/g, "X")
    .replace(/<\/?\d+>/g, "")
    .replace(/\{\d+\}/g, "X")
    .replace(/\s+/g, " ")
    .trim();
}

/**
 * STE strips persuasion by design, so the portal's marketing pages (home,
 * features, blog, roadmap) are out of scope. Its docs are in scope. A string
 * is linted when any component that uses it is in scope.
 */
function inScope(reference: string): boolean {
  if (!reference.startsWith("../portal/")) return true;
  return reference.includes("/docs/") || /\/Docs\w*\.svelte$/.test(reference);
}

/** One `rule<TAB>msgid` per line. A listed pair is a deliberate exception. */
function readExceptions(): Set<string> {
  if (!fs.existsSync(exceptionsPath)) return new Set();
  return new Set(
    fs
      .readFileSync(exceptionsPath, "utf8")
      .split(/\r?\n/)
      .filter((l) => l.trim() !== "" && !l.startsWith("#")),
  );
}

const entries = readCatalog(catalogPath);
const comparisons = findTranslatedComparisons(entries, appDir);
if (comparisons.size > 0) {
  console.error(
    "A file compares against a string the catalog translates. In another locale the comparison never matches. Compare against a generated enum or a constant in a plain .ts module.",
  );
  for (const [file, list] of comparisons) {
    for (const f of list) console.error(`  ${file}:${f.line} "${f.literal}"`);
  }
  process.exit(1);
}

const unique = [
  ...new Map(
    entries
      .filter((e) => e.references.some(inScope))
      .map((e) => [e.msgid, e]),
  ).values(),
];

const workDir = fs.mkdtempSync(path.join(os.tmpdir(), "nocturne-ui-copy-"));
const copyFile = path.join(workDir, "strings.uicopy");
const lineToEntry: Entry[] = [];
const lines: string[] = [];
for (const entry of unique) {
  const prose = toProse(entry.msgid);
  if (prose === "") continue;
  lineToEntry[lines.length + 1] = entry;
  lines.push(prose, "");
}
fs.writeFileSync(copyFile, lines.join("\n"));

let report: Record<string, ValeAlert[]> = {};
let valeFailure: ValeError | undefined;
try {
  report = runVale(repoRoot, copyFile, minLevel);
} catch (e) {
  if (!(e instanceof ValeError)) throw e;
  valeFailure = e;
} finally {
  fs.rmSync(workDir, { recursive: true, force: true });
}
if (valeFailure) {
  console.error(valeFailure.message);
  process.exit(2);
}

const exceptions = readExceptions();
const findings: Finding[] = Object.values(report)
  .flat()
  .filter((a) => !onlyRule || a.Check === onlyRule)
  .map((a) => {
    const entry = lineToEntry[a.Line];
    return {
      rule: a.Check,
      severity: a.Severity,
      message: a.Message,
      match: a.Match,
      msgid: entry.msgid,
      references: [...new Set(entry.references)],
    };
  })
  .filter((f) => !exceptions.has(`${f.rule}\t${f.msgid}`));

const docs = docsDirs.map((dir) => lintDocsProse(repoRoot, dir, minLevel));
const docsFindings = docs
  .flatMap((pass) => pass.findings)
  .filter((f) => !onlyRule || f.rule === onlyRule);
const docsError = docs.find((pass) => pass.error)?.error;
if (docsError) {
  console.error(`The docs pass did not run: ${docsError}`);
}

const controlProblems = docsDirs.flatMap((dir) =>
  findControlProblems(repoRoot, dir),
);

const tally = (list: { severity: Level }[]) =>
  levels
    .map((l) => `${list.filter((f) => f.severity === l).length} ${l}s`)
    .reverse()
    .join(", ");

if (asJson) {
  console.log(
    JSON.stringify(
      { strings: findings, docs: docsFindings, controlProblems },
      null,
      2,
    ),
  );
} else {
  const byRule = Map.groupBy(findings, (f) => f.rule);
  for (const [rule, group] of [...byRule].sort((a, b) =>
    a[0].localeCompare(b[0]),
  )) {
    console.log(`\n${rule} (${group[0].severity}, ${group.length})`);
    for (const f of group) {
      console.log(`  "${f.msgid}"`);
      console.log(`    ${f.message}`);
      for (const ref of f.references) console.log(`    ${ref}`);
    }
  }
  console.log(`\n${unique.length} strings checked: ${tally(findings)}.`);

  const docsByRule = Map.groupBy(docsFindings, (f) => f.rule);
  for (const [rule, group] of [...docsByRule].sort((a, b) =>
    a[0].localeCompare(b[0]),
  )) {
    console.log(`\n${rule} (docs, ${group.length})`);
    for (const f of group) {
      console.log(`  ${f.file}:${f.line} "${f.match}"`);
      console.log(`    ${f.message}`);
    }
  }
  const docsMode = gateDocs
    ? "gating"
    : "report only; --gate-docs makes them fail";
  const docsTally = docsError ? "did not run" : tally(docsFindings);
  console.log(`\nDocs pages (${docsMode}): ${docsTally}.`);

  if (controlProblems.length > 0) {
    console.log(
      `\nA Vale control must stand alone on one line. One that stops linting needs a reason, an HTML comment of at least three words on the line before or after it, and a later control that starts linting again in the exact form (${docsMode}).`,
    );
    for (const c of controlProblems) {
      console.log(`  ${c.file}:${c.line} ${c.text} (${c.problem})`);
    }
  }
}

if (gateDocs && docsError) process.exit(2);
if (gateDocs && controlProblems.length > 0) process.exit(1);
const failing = [...findings, ...(gateDocs ? docsFindings : [])];
process.exit(failing.some((f) => f.severity === "error") ? 1 : 0);
