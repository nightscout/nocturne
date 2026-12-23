// Moves a branch to a commit that GitHub already holds, over SSH with a deploy key. The API cannot:
// it takes a token, and a ruleset lets no workflow token bypass the merge queue.

const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");

// https://api.github.com/meta, `ssh_keys`.
const GITHUB_HOST_KEY = "github.com ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl\n";

function pushWithDeployKey({ owner, repo, branch, sha, key, url = `git@github.com:${owner}/${repo}.git` }) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "deploy-key-"));
  try {
    const keyFile = path.join(dir, "key");
    fs.writeFileSync(keyFile, key.endsWith("\n") ? key : `${key}\n`, { mode: 0o600 });
    const knownHosts = path.join(dir, "known_hosts");
    fs.writeFileSync(knownHosts, GITHUB_HOST_KEY);
    const git = (...args) =>
      execFileSync("git", ["-C", path.join(dir, "repo"), ...args], {
        stdio: "pipe",
        encoding: "utf8",
        env: {
          ...process.env,
          GIT_SSH_COMMAND: `ssh -i "${keyFile}" -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile="${knownHosts}"`,
        },
      });
    execFileSync("git", ["init", "--quiet", "--bare", path.join(dir, "repo")]);
    // Two commits deep: with the parent, which is the branch's tip, the push sends only what is new.
    git("fetch", "--quiet", "--depth=2", url, sha);
    git("push", "--quiet", url, `${sha}:refs/heads/${branch}`);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

module.exports = { pushWithDeployKey };
