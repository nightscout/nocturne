// node --test .github/scripts/pull-request-run.test.cjs
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");

/**
 * Runs the script as run 100 of the head "mine", with a `gh` that answers with the given pull request
 * (`draft head`) and newest run (`id conclusion`), each a list for one answer after the other. Returns the outputs and the runs started again.
 */
function decide({ pull = "false mine", newest = "100 null", eventDraft = false, rerun = true }) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "pull-request-run-"));
  try {
    const gh = [
      "#!/usr/bin/env bash",
      'answer() { echo x >> "$1.asked"; sed -n "$(wc -l < "$1.asked")p;\\$p" "$1" | head -1; }',
      'case "$*" in',
      `  *"/rerun"*) echo "$*" >> reruns; ${rerun ? "exit 0" : "exit 1"} ;;`,
      `  *"/actions/workflows/tests.yml/runs?"*) answer newest ;;`,
      `  *"/pulls/7 "*) ${pull ? "answer pull" : "exit 1"} ;;`,
      "  *) exit 2 ;;",
      "esac",
      "",
    ].join("\n");
    fs.writeFileSync(path.join(dir, "gh"), gh, { mode: 0o755 });
    fs.writeFileSync(path.join(dir, "output"), "");
    for (const [name, answers] of Object.entries({ pull, newest })) {
      fs.writeFileSync(path.join(dir, name), [answers].flat().map((line) => `${line}\n`).join(""));
    }
    const script = path.join(__dirname, "pull-request-run.sh").replaceAll("\\", "/");
    execFileSync("bash", ["-c", 'PATH="$PWD:$PATH" bash "$1"', "bash", script], {
      cwd: dir,
      stdio: "pipe",
      env: {
        ...process.env,
        GITHUB_OUTPUT: "output",
        GITHUB_REPOSITORY: "o/r",
        GITHUB_RUN_ID: "100",
        GITHUB_WORKFLOW_REF: "o/r/.github/workflows/tests.yml@refs/pull/7/merge",
        NUMBER: "7",
        HEAD_SHA: "mine",
        EVENT_DRAFT: String(eventDraft),
        RETRY_SECONDS: "0",
      },
    });
    const outputs = Object.fromEntries(fs.readFileSync(path.join(dir, "output"), "utf8").trim().split("\n").map((l) => l.split("=")));
    const file = path.join(dir, "reruns");
    const reruns = fs.existsSync(file) ? fs.readFileSync(file, "utf8").match(/runs\/\d+/g) : [];
    return { ...outputs, reruns };
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

const WORK = { draft: "false", skip: "false", reruns: [] };

test("the newest run of a ready pull request does the work", () => {
  assert.deepEqual(decide({}), WORK);
});

test("a draft is skipped, unless it is ready by now", () => {
  assert.deepEqual(decide({ eventDraft: true, pull: "true mine" }), { draft: "true", skip: "true", reruns: [] });
  assert.deepEqual(decide({ eventDraft: true, pull: "false mine" }), WORK);
});

test("an event that says ready is believed over an older answer", () => {
  assert.deepEqual(decide({ pull: "true mine" }), WORK);
});

test("a cancelled newer run is started again, and this one does nothing", () => {
  assert.deepEqual(decide({ newest: "101 cancelled" }), { draft: "false", skip: "true", reruns: ["runs/101"] });
});

test("a newer run that is still being cancelled is waited for", () => {
  assert.deepEqual(decide({ newest: ["101 null", "101 null", "101 cancelled"] }).reruns, ["runs/101"]);
});

test("a newer run that was not cancelled is left alone", () => {
  assert.deepEqual(decide({ newest: "101 success" }), { draft: "false", skip: "true", reruns: [] });
  assert.deepEqual(decide({ newest: "101 failure" }), { draft: "false", skip: "true", reruns: [] });
});

test("the run of a newer head is started again whatever its number", () => {
  assert.deepEqual(decide({ pull: "false next", newest: "99 cancelled" }), { draft: "false", skip: "true", reruns: ["runs/99"] });
});

test("a run that the list does not show yet does the work", () => {
  assert.deepEqual(decide({ newest: "99 cancelled" }), WORK);
  assert.deepEqual(decide({ newest: "" }), WORK);
  assert.deepEqual(decide({ pull: "false next", newest: "" }), WORK);
});

test("an older head in the answer does not stop the only run of a new commit", () => {
  assert.deepEqual(decide({ pull: ["false old", "false mine"], newest: "100 null" }), WORK);
  assert.deepEqual(decide({ pull: "false old", newest: "90 success" }), WORK);
});

test("the job fails when the newest run cannot be started again or does not end", () => {
  assert.throws(() => decide({ newest: "101 cancelled", rerun: false }));
  assert.throws(() => decide({ newest: "101 null" }));
});

test("the job fails when GitHub does not answer", () => {
  assert.throws(() => decide({ pull: "" }));
});
