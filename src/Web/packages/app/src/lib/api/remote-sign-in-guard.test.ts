// Reads text, not code. It cannot see a 401 tested other than as `== 401` or
// thrown other than as `error(401`, nor an arm in a helper declared above every
// remote function in its file; an arm belongs to the remote function declared
// last above it, so a helper written below a query counts as the query's.
import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

const SRC = fileURLToPath(new URL("../..", import.meta.url));

const REMOTE_FUNCTION = /=\s*(query|command|form)\b/g;
const UNAUTHORIZED_ARM = /===?\s*401\b[^;]*;|\berror\(\s*401\b/g;

type Offence = { file: string; line: number };

const handWrittenRemotes = () =>
  sourceFiles(SRC, { extensions: [".remote.ts"], skip: ["generated"] }).map(
    (path) => ({
      file: relative(SRC, path).replaceAll("\\", "/"),
      source: readFileSync(path, "utf8"),
    })
  );

const lineOf = (source: string, index: number) =>
  source.slice(0, index).split("\n").length;

/** The kind of remote function declared last before `index`, if any. */
function enclosingKind(source: string, index: number): string | undefined {
  let kind: string | undefined;
  for (const match of source.matchAll(REMOTE_FUNCTION)) {
    if (match.index! > index) break;
    kind = match[1];
  }
  return kind;
}

function ownSignInAddresses(files = handWrittenRemotes()): Offence[] {
  return files.flatMap(({ file, source }) =>
    [...source.matchAll(/\bsignInAddress\s*\(/g)].map((match) => ({
      file,
      line: lineOf(source, match.index!),
    }))
  );
}

/**
 * A query answers every 401 it sees. A command or form may read a 401 as a
 * value it returns, so only a 401 it throws, or answers as a query would, is an
 * arm of its own.
 */
function isOwnArm(kind: string | undefined, arm: string): boolean {
  if (kind === "query") return !arm.includes("answerUnauthorizedQuery");
  if (kind === "command" || kind === "form")
    return /\berror\(\s*401\b|answerUnauthorizedQuery/.test(arm);
  return false;
}

function armsOfTheirOwn(files = handWrittenRemotes()): Offence[] {
  return files.flatMap(({ file, source }) =>
    [...source.matchAll(UNAUTHORIZED_ARM)]
      .filter((match) =>
        isOwnArm(enclosingKind(source, match.index!), match[0])
      )
      .map((match) => ({ file, line: lineOf(source, match.index!) }))
  );
}

describe("a hand-written remote function refused as unauthenticated", () => {
  it(
    "never builds a sign-in address itself",
    () => {
      const files = handWrittenRemotes();

      expect(files.length).toBeGreaterThan(20);
      expect(ownSignInAddresses(files)).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it(
    "answers a query through answerUnauthorizedQuery, and a command or form through answerUnauthorizedCommand",
    () => {
      const files = handWrittenRemotes();

      expect(files.length).toBeGreaterThan(20);
      expect(armsOfTheirOwn(files)).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("sees an arm of a query's, a command's or a form's own", () => {
    const source = [
      "export const read = query(async () => {",
      "  if (!locals.isAuthenticated) throw error(401, 'Unauthorized');",
      "  try { return await api.read(); } catch (err) {",
      "    if (status === 401) error(401, 'Unauthorized');",
      "    if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();",
      "  }",
      "});",
      "export const save = form(async () => {",
      "  if (response.status === 401) throw error(401, 'Unauthorized');",
      "  throw redirect(303, locals.signInAddress());",
      "});",
      "export const add = command(async () => {",
      "  if (status === 401) locals.answerUnauthorizedQuery();",
      "  if (status === 401) locals.answerUnauthorizedCommand();",
      "  return { refused: errorStatus(err) === 401 };",
      "});",
    ].join("\n");
    const files = [{ file: "x.remote.ts", source }];

    expect(armsOfTheirOwn(files)).toEqual([
      { file: "x.remote.ts", line: 2 },
      { file: "x.remote.ts", line: 4 },
      { file: "x.remote.ts", line: 9 },
      { file: "x.remote.ts", line: 13 },
    ]);
    expect(ownSignInAddresses(files)).toEqual([
      { file: "x.remote.ts", line: 10 },
    ]);
  });
});
