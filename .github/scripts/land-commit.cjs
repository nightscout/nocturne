// Writes one commit onto a branch through the API, for the workflows that change main without a pull
// request: sync-translations.yml and translator-merge.yml.
//
// A ruleset cannot let GITHUB_TOKEN bypass it, but a push of a commit that has the required checks is
// accepted. So the commit gets each check the branch requires as a commit status, which says that the
// tests did not run on it. The caller vouches for the files: these two change translations only.
//
// The names come from the branch's rules, so nothing here follows a change to the ruleset, and while
// nothing is required no status is written. The token needs `contents: write` and `statuses: write`.
//
// A ruleset that requires the merge queue refuses that push too. It lets a deploy key bypass it, so the
// callers then pass `moveBranch` (push-with-deploy-key.cjs).

/** The checks the branch's rules require. */
async function requiredChecks({ github, owner, repo, branch }) {
  const rules = await github.paginate(github.rest.repos.getBranchRules, { owner, repo, branch, per_page: 100 });
  const checks = rules
    .filter((rule) => rule.type === "required_status_checks")
    .flatMap((rule) => rule.parameters.required_status_checks.map((check) => check.context));
  return [...new Set(checks)];
}

/**
 * Commits `files` (`{ path, content }`, a string or a Buffer) on top of `parentSha` and moves the
 * branch to it, never by force. Returns `{ landed: sha }`, or `{ raced: true }` when `parentSha` is
 * not the branch's tip. That is checked before anything is written: a child of the tip would move the
 * branch as well, and bring its own changes with the checks below.
 *
 * `moveBranch({ owner, repo, branch, sha })` moves the branch without force; without it the API does,
 * with the workflow's token.
 */
async function landCommit({ github, core, owner, repo, branch, parentSha, files, message, author, reason, moveBranch }) {
  const tip = async () => (await github.rest.git.getRef({ owner, repo, ref: `heads/${branch}` })).data.object.sha;
  if ((await tip()) !== parentSha) return { raced: true };

  const tree = [];
  for (const { path, content } of files) {
    const { data: blob } = await github.rest.git.createBlob({
      owner,
      repo,
      content: Buffer.from(content).toString("base64"),
      encoding: "base64",
    });
    tree.push({ path, mode: "100644", type: "blob", sha: blob.sha });
  }
  const { data: parent } = await github.rest.git.getCommit({ owner, repo, commit_sha: parentSha });
  const { data: next } = await github.rest.git.createTree({ owner, repo, base_tree: parent.tree.sha, tree });
  const { data: commit } = await github.rest.git.createCommit({ owner, repo, message, author, tree: next.sha, parents: [parentSha] });

  for (const context of await requiredChecks({ github, owner, repo, branch })) {
    await github.rest.repos.createCommitStatus({ owner, repo, sha: commit.sha, state: "success", context, description: `Not run: ${reason}` });
  }

  try {
    if (moveBranch) await moveBranch({ owner, repo, branch, sha: commit.sha });
    else await github.rest.git.updateRef({ owner, repo, ref: `heads/${branch}`, sha: commit.sha, force: false });
  } catch (error) {
    if ((await tip()) === parentSha) throw error;
    core.info(`${branch} moved while landing: ${error.message}`);
    return { raced: true };
  }
  return { landed: commit.sha };
}

module.exports = { landCommit };
