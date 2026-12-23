// node --test .github/scripts/land-commit.test.cjs
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { landCommit } = require("./land-commit.cjs");

/** A GitHub API double that records what is written, in order. */
function fake({ rules = [], updateRef = () => {}, tips = ["base"] } = {}) {
  const calls = [];
  const record = (name, data) => async (args) => {
    calls.push([name, args]);
    return { data };
  };
  const github = {
    paginate: async (fn, args) => (await fn(args)).data,
    rest: {
      repos: { getBranchRules: async () => ({ data: rules }), createCommitStatus: record("status", {}) },
      git: {
        createBlob: record("blob", { sha: "blob" }),
        getCommit: async () => ({ data: { tree: { sha: "base-tree" } } }),
        createTree: record("tree", { sha: "tree" }),
        createCommit: record("commit", { sha: "next" }),
        updateRef: async (args) => {
          calls.push(["ref", args]);
          updateRef();
        },
        getRef: async () => ({ data: { object: { sha: tips.length > 1 ? tips.shift() : tips[0] } } }),
      },
    },
  };
  return { github, calls, of: (name) => calls.filter(([n]) => n === name).map(([, args]) => args) };
}

const land = (github) =>
  landCommit({
    github,
    core: { info() {} },
    owner: "o",
    repo: "r",
    branch: "main",
    parentSha: "base",
    files: [{ path: "a.po", content: "é" }],
    message: "m",
    reason: "why",
  });

const required = (...contexts) => ({ type: "required_status_checks", parameters: { required_status_checks: contexts.map((context) => ({ context })) } });

test("writes each required check once, before it moves the branch", async () => {
  const f = fake({ rules: [required("a", "b"), { type: "deletion" }, required("b")] });
  assert.deepEqual(await land(f.github), { landed: "next" });
  assert.deepEqual(f.of("status").map((s) => [s.sha, s.context, s.state, s.description]), [
    ["next", "a", "success", "Not run: why"],
    ["next", "b", "success", "Not run: why"],
  ]);
  assert.equal(f.calls.at(-1)[0], "ref");
  assert.equal(f.of("ref")[0].force, false);
  assert.deepEqual(f.of("commit")[0].parents, ["base"]);
  assert.equal(Buffer.from(f.of("blob")[0].content, "base64").toString(), "é");
});

test("writes nothing on a parent that is not the branch's tip", async () => {
  const f = fake({ tips: ["other"] });
  assert.deepEqual(await land(f.github), { raced: true });
  assert.deepEqual(f.calls, []);
});

test("writes no status while nothing is required", async () => {
  const f = fake();
  assert.deepEqual(await land(f.github), { landed: "next" });
  assert.deepEqual(f.of("status"), []);
});

test("tells a branch that moved from a refused update", async () => {
  const refuse = () => {
    throw new Error("Repository rule violations found");
  };
  assert.deepEqual(await land(fake({ updateRef: refuse, tips: ["base", "other"] }).github), { raced: true });
  await assert.rejects(land(fake({ updateRef: refuse }).github), /rule violations/);
});
