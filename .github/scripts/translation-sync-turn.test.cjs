// node --test .github/scripts/translation-sync-turn.test.cjs
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { SYNC_MESSAGE, syncTurn } = require("./translation-sync-turn.cjs");

const NOW = Date.parse("2026-01-02T12:00:00Z");
const hoursAgo = (hours) => new Date(NOW - hours * 60 * 60 * 1000).toISOString();
const commit = (hours, message = SYNC_MESSAGE) => ({
  // The author's date is the one a rebase or a squash may keep from long before.
  commit: { message, author: { date: hoursAgo(500) }, committer: { date: hoursAgo(hours) } },
});

/** Runs the decision against a repository with `groups` waiting and `commits`, newest first. */
async function turn({ groups = 1, commits }) {
  const asked = {};
  const warnings = [];
  const github = {
    paginate: async (fn, args) => (await fn(args)).data,
    rest: {
      git: {
        listMatchingRefs: async (args) => {
          asked.refs = args;
          return { data: Array.from({ length: groups }, () => ({})) };
        },
      },
      repos: {
        listCommits: async (args) => {
          asked.commits = args;
          if (commits instanceof Error) throw commits;
          return { data: commits };
        },
      },
    },
  };
  const core = { warning: (message) => warnings.push(message) };
  const result = await syncTurn({ github, core, owner: "o", repo: "r", branch: "main", now: NOW });
  return { ...result, asked, warnings };
}

test("waits for a busy queue while the last sync is under 20 hours old", async () => {
  const { land, notice } = await turn({ groups: 3, commits: [commit(19.99)] });
  assert.equal(land, false);
  assert.match(notice, /last sync is 19 hour\(s\) old.*testing 3 group.*waits/);
});

test("lands on a busy queue once the last sync is 20 hours old", async () => {
  for (const hours of [20, 24, 300]) {
    const { land, notice } = await turn({ groups: 3, commits: [commit(hours)] });
    assert.equal(land, true);
    assert.match(notice, new RegExp(`last sync is ${hours} hour\\(s\\) old.*testing 3 group.*lands.*20 hours`));
  }
});

test("lands on an empty queue whatever the age", async () => {
  for (const [commits, age] of [[[commit(1)], /last sync is 1 hour\(s\) old/], [[], /unknown/]]) {
    const { land, notice } = await turn({ groups: 0, commits });
    assert.equal(land, true);
    assert.match(notice, age);
    assert.match(notice, /queue is empty.*lands/);
  }
});

test("takes the age from the newest sync, not from another change to the catalogues", async () => {
  const other = [commit(1, "Update Spanish translation"), commit(2, `Revert "${SYNC_MESSAGE}"`), commit(3, `fix: x\n\n${SYNC_MESSAGE}`)];
  assert.equal((await turn({ commits: [...other, commit(21), commit(40)] })).land, true);
  assert.equal((await turn({ commits: [...other, commit(5), commit(40)] })).land, false);
});

test("lands when it cannot tell the age", async () => {
  const undated = { commit: { message: SYNC_MESSAGE, committer: null } };
  const unreadable = { commit: { message: SYNC_MESSAGE, committer: { date: "?" } } };
  for (const commits of [[], [commit(1, "other")], [undated], [unreadable], new Error("502")]) {
    const { land, notice, warnings } = await turn({ commits });
    assert.equal(land, true);
    assert.match(notice, /age of the last sync is unknown.*lands/);
    assert.equal(warnings.length, commits instanceof Error || commits[0] === undated ? 1 : 0);
  }
});

test("reads the branch's queue and the branch's catalogues", async () => {
  const { asked } = await turn({ commits: [commit(1)] });
  assert.equal(asked.refs.ref, "heads/gh-readonly-queue/main/");
  assert.equal(asked.commits.sha, "main");
  assert.equal(asked.commits.path, "src/Web/locales");
});
