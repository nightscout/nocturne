// Decides whether a run of sync-translations.yml may push to main now. The comment at the top of that
// workflow has the rule.

const SYNC_MESSAGE = "chore: sync translations [skip ci]";
const OVERDUE_HOURS = 20;
const HOUR = 60 * 60 * 1000;

/**
 * Hours since the newest sync commit on `branch`, or undefined when that cannot be told. One page is
 * enough: 100 later changes to the catalogues without a sync count as unknown, which lands.
 */
async function hoursSinceSync({ github, core, owner, repo, branch, now }) {
  try {
    const { data: commits } = await github.rest.repos.listCommits({ owner, repo, sha: branch, path: "src/Web/locales", per_page: 100 });
    const sync = commits.find(({ commit }) => commit.message.split("\n")[0] === SYNC_MESSAGE);
    const hours = (now - Date.parse(sync?.commit.committer.date)) / HOUR;
    return Number.isNaN(hours) ? undefined : hours;
  } catch (error) {
    core.warning(`Could not read the last sync: ${error.message}`);
    return undefined;
  }
}

/** Returns `{ land, notice }`; `notice` says how old the last sync is and why the run lands or waits. */
async function syncTurn({ github, core, owner, repo, branch, now = Date.now() }) {
  const queued = await github.paginate(github.rest.git.listMatchingRefs, { owner, repo, ref: `heads/gh-readonly-queue/${branch}/`, per_page: 100 });
  const hours = await hoursSinceSync({ github, core, owner, repo, branch, now });
  const age = hours === undefined ? "The age of the last sync is unknown" : `The last sync is ${Math.floor(hours)} hour(s) old`;

  if (queued.length === 0) return { land: true, notice: `${age}. The merge queue is empty, so this run lands the catalogues.` };

  const queue = `the merge queue is testing ${queued.length} group(s), which a push to ${branch} restarts`;
  if (hours < OVERDUE_HOURS) {
    return { land: false, notice: `${age} and ${queue}. This run waits: a later run lands the catalogues.` };
  }
  const why = hours === undefined ? "it may be overdue" : `${OVERDUE_HOURS} hours is the limit`;
  return { land: true, notice: `${age} and ${queue}. This run lands the catalogues all the same: ${why}.` };
}

module.exports = { SYNC_MESSAGE, syncTurn };
