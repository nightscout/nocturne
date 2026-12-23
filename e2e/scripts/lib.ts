// Shared plumbing for the e2e scripts: locating docker, running commands, and building the two
// production images only when their inputs changed.

import { spawn, spawnSync, type SpawnOptions } from "node:child_process";
import { createHash } from "node:crypto";
import { chmodSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export const E2E_DIR = resolve(dirname(fileURLToPath(import.meta.url)), "..");
export const REPO_ROOT = resolve(E2E_DIR, "..");
/** Where the API container writes .NET crash dumps and crash reports (`/crash-dumps` inside it). */
export const CRASH_DIR = join(E2E_DIR, "crash-dumps");

/** Ports and hosts the stack publishes; overridable so two checkouts can run side by side. */
export const config = {
  apiPort: Number(process.env.E2E_API_PORT ?? 1630),
  webPort: Number(process.env.E2E_WEB_PORT ?? 1631),
  postgresPort: Number(process.env.E2E_POSTGRES_PORT ?? 1633),
  mocksPort: Number(process.env.E2E_MOCKS_PORT ?? 1634),
};

/**
 * Docker on a developer Mac is often OrbStack, whose CLI and socket are not on a non-login
 * shell's PATH. Fall back to them when the docker on PATH cannot reach a daemon.
 */
export function dockerEnv(): NodeJS.ProcessEnv {
  const env = { ...process.env };
  const orbBin = join(homedir(), ".orbstack", "bin");
  const orbSock = join(homedir(), ".orbstack", "run", "docker.sock");
  const reachable = spawnSync("docker", ["info", "--format", "{{.ServerVersion}}"], { env, stdio: "ignore" });
  if (reachable.status !== 0 && existsSync(orbSock)) {
    env.PATH = `${orbBin}:${env.PATH ?? ""}`;
    env.DOCKER_HOST ??= `unix://${orbSock}`;
  }
  return env;
}

const env = dockerEnv();

const WINDOWS_SHIMS = new Set(["pnpm"]);

/**
 * pnpm is a `.cmd` shim on some Windows installs, which Node refuses to spawn without a shell. The
 * shim goes through cmd as one command string, resolved by bare name so a `.exe` install works too.
 * Everything else, and every other platform, spawns directly.
 */
function invocation(cmd: string, args: string[]): { file: string; args: string[]; options: { shell?: true } } {
  if (process.platform !== "win32" || !WINDOWS_SHIMS.has(cmd)) return { file: cmd, args, options: {} };
  return { file: [cmd, ...args.map(quoteForCmd)].join(" "), args: [], options: { shell: true } };
}

function quoteForCmd(arg: string): string {
  if (/^[\w@+=:,./\\-]+$/.test(arg)) return arg;
  // cmd expands %VAR% even inside quotes, and a quote cannot be escaped portably.
  if (/["%\r\n]/.test(arg)) throw new Error(`cannot pass ${JSON.stringify(arg)} through cmd`);
  // A backslash before the closing quote would escape it, so trailing backslashes are doubled.
  return `"${arg.replace(/(\\+)$/, "$1$1")}"`;
}

export function run(cmd: string, args: string[], opts: SpawnOptions = {}): Promise<number> {
  return new Promise((resolvePromise, reject) => {
    const call = invocation(cmd, args);
    const child = spawn(call.file, call.args, { stdio: "inherit", env, cwd: REPO_ROOT, ...call.options, ...opts });
    child.on("error", reject);
    child.on("exit", (code, signal) => resolvePromise(code ?? (signal ? 1 : 0)));
  });
}

export async function mustRun(cmd: string, args: string[], opts: SpawnOptions = {}): Promise<void> {
  const code = await run(cmd, args, opts);
  if (code !== 0) throw new Error(`${cmd} ${args.join(" ")} exited with ${code}`);
}

export function capture(cmd: string, args: string[], opts: { cwd?: string } = {}): string {
  const call = invocation(cmd, args);
  const result = spawnSync(call.file, call.args, {
    env, cwd: opts.cwd ?? REPO_ROOT, encoding: "utf8", maxBuffer: 64 * 1024 * 1024, ...call.options,
  });
  if (result.status !== 0) throw new Error(`${cmd} ${args.join(" ")} failed: ${result.stderr}`);
  return result.stdout;
}

export function compose(project: string, args: string[], extraEnv: NodeJS.ProcessEnv = {}): Promise<number> {
  // Created here rather than left to the bind mount, which would make it root-owned, and opened to
  // everyone because the API runs as the image's non-root `app` user.
  if (mkdirSync(CRASH_DIR, { recursive: true })) chmodSync(CRASH_DIR, 0o777);
  return run("docker", ["compose", "-p", project, "-f", join(E2E_DIR, "docker-compose.yml"), ...args], {
    env: { ...env, ...extraEnv },
  });
}

/**
 * A one-off container of `service` (`docker compose run --rm --no-deps`) beside whatever the project
 * already runs, with `options` before the service and `command` after it. Removed if it still runs
 * after `timeoutMs`, which `timedOut` reports.
 */
export async function composeRun(
  project: string,
  service: string,
  { options = [], command = [] }: { options?: string[]; command?: string[] },
  extraEnv: NodeJS.ProcessEnv,
  timeoutMs: number,
): Promise<{ code: number; timedOut: boolean }> {
  const name = `${project}-${service}-run-${Date.now()}`;
  let timedOut = false;
  const timer = setTimeout(() => {
    timedOut = true;
    spawnSync("docker", ["rm", "--force", name], { env, stdio: "ignore" });
  }, timeoutMs);
  try {
    const code = await compose(project, ["run", "--rm", "--no-deps", "--name", name, ...options, service, ...command], extraEnv);
    return { code, timedOut };
  } finally {
    clearTimeout(timer);
  }
}

/**
 * {@link composeRun} with the container's standard output captured rather than shown; its standard
 * error is shown. A timed-out run reports code 1.
 */
export function composeCapture(
  project: string,
  service: string,
  command: string[],
  extraEnv: NodeJS.ProcessEnv,
  timeoutMs: number,
): { code: number; stdout: string; timedOut: boolean } {
  const name = `${project}-${service}-run-${Date.now()}`;
  const result = spawnSync("docker", ["compose", "-p", project, "-f", join(E2E_DIR, "docker-compose.yml"),
    "run", "--rm", "--no-deps", "--name", name, service, ...command], {
    env: { ...env, ...extraEnv }, cwd: REPO_ROOT, encoding: "utf8", maxBuffer: 64 * 1024 * 1024,
    stdio: ["ignore", "pipe", "inherit"], timeout: timeoutMs,
  });
  const timedOut = result.error !== undefined || result.signal !== null;
  if (timedOut) spawnSync("docker", ["rm", "--force", name], { env, stdio: "ignore" });
  return { code: result.status ?? 1, stdout: result.stdout ?? "", timedOut };
}

/** Run before a stack starts, so the artifact holds only this run's crash dumps. */
export function clearCrashDumps() {
  rmSync(CRASH_DIR, { recursive: true, force: true });
}

/**
 * Writes the compose logs to e2e/docker-compose-logs.txt, then prints each container's exit state
 * and any crash dump, so a container that died is diagnosable from the job log. Each part only
 * logs its own failure: this runs on the way to rethrowing the original error and tearing down.
 */
export function reportFailure(project: string, { printLogs }: { printLogs: boolean }) {
  const composeArgs = ["compose", "-p", project, "-f", join(E2E_DIR, "docker-compose.yml")];
  try {
    const logs = capture("docker", [...composeArgs, "logs", "--no-color", "--timestamps"]);
    writeFileSync(join(E2E_DIR, "docker-compose-logs.txt"), logs);
    if (printLogs) console.log(`[e2e] docker compose logs:\n${logs}`);
  } catch (err) {
    console.error(`[e2e] could not capture the compose logs: ${err instanceof Error ? err.message : err}`);
  }

  let ids: string[] = [];
  try {
    ids = capture("docker", [...composeArgs, "ps", "--all", "--quiet"]).split("\n").filter(Boolean);
  } catch (err) {
    console.error(`[e2e] could not list the containers: ${err instanceof Error ? err.message : err}`);
  }
  if (ids.length > 0) {
    const state = "{{.Name}} status={{.State.Status}} exit={{.State.ExitCode}} oomKilled={{.State.OOMKilled}}"
      + " restarts={{.RestartCount}}{{if .State.Health}} health={{.State.Health.Status}}{{end}}"
      + " started={{.State.StartedAt}} finished={{.State.FinishedAt}}{{if .State.Error}} error={{.State.Error}}{{end}}";
    try {
      console.log(`[e2e] container states:\n${capture("docker", ["inspect", "--format", state, ...ids])}`);
    } catch (err) {
      console.error(`[e2e] could not inspect the containers: ${err instanceof Error ? err.message : err}`);
    }
  }

  try {
    const dumps = existsSync(CRASH_DIR) ? readdirSync(CRASH_DIR) : [];
    console.log(dumps.length > 0
      ? `[e2e] crash dumps in e2e/crash-dumps: ${dumps.join(", ")}`
      : "[e2e] no crash dumps in e2e/crash-dumps");
  } catch (err) {
    console.error(`[e2e] could not list the crash dumps: ${err instanceof Error ? err.message : err}`);
  }
}

/**
 * A content hash of a set of repo paths: the committed tree ids from HEAD, plus the bytes of
 * every modified or untracked file under them, so an uncommitted edit changes the hash too.
 * Excluded subtrees are pathspec exclusions (`:!src/Web`).
 */
export function inputsHash(paths: string[], salt = ""): string {
  const hash = createHash("sha256").update(salt);
  const include = paths.filter((p) => !p.startsWith(":!"));
  const exclude = paths.filter((p) => p.startsWith(":!")).map((p) => p.slice(2));
  hash.update(capture("git", ["ls-tree", "-r", "-t", "HEAD", "--", ...include])
    .split("\n")
    .filter((line) => !exclude.some((ex) => line.split("\t")[1]?.startsWith(ex)))
    .join("\n"));
  const dirty = capture("git", ["status", "--porcelain=v1", "-uall", "-z", "--", ...paths]).split("\0").filter(Boolean);
  for (const entry of dirty) {
    const file = entry.slice(3);
    const full = join(REPO_ROOT, file);
    hash.update(entry);
    if (existsSync(full) && statSync(full).isFile()) hash.update(readFileSync(full));
  }
  return hash.digest("hex").slice(0, 16);
}

export function imageExists(ref: string): boolean {
  return spawnSync("docker", ["image", "inspect", ref], { env, stdio: "ignore" }).status === 0;
}

const API_INPUTS = [
  "src", ":!src/Web", ":!src/Portal", ":!src/Desktop", "crates", "scripts/Shared",
  "scripts/alerts-native-build.cs", "Directory.Packages.props", "global.json",
];
const WEB_INPUTS = ["src/Web", "Dockerfile.web"];
const GENERATED_CLIENT = join(REPO_ROOT, "src/Web/packages/app/src/lib/api");
const CLIENT_PACKAGE_SRC = join(REPO_ROOT, "src/Web/packages/api-client/src");
const CLIENT_STAMP = join(E2E_DIR, ".state", "client-generated-from");

export interface Images {
  api: string;
  web: string;
}

function dockerArch(): "amd64" | "arm64" {
  return capture("docker", ["version", "--format", "{{.Server.Arch}}"]).trim() === "arm64" ? "arm64" : "amd64";
}

/**
 * The API image the release pipeline publishes, built the same way: the SDK container build
 * (`dotnet publish -p:PublishProfile=DefaultContainer`), for the daemon's own architecture only.
 */
async function buildApi(ref: string) {
  const [repository, tag] = ref.split(":");
  const rid = dockerArch() === "arm64" ? "linux-arm64" : "linux-x64";
  // The API refuses to start without the nocturne_alerts native library, which the publish packs
  // only when it has been built.
  const nativeProperties = join(E2E_DIR, ".state", "alerts-native-properties");
  mkdirSync(dirname(nativeProperties), { recursive: true });
  await mustRun("dotnet", ["run", "scripts/alerts-native-build.cs", rid, nativeProperties]);
  await mustRun("dotnet", [
    "publish", "src/API/Nocturne.API/Nocturne.API.csproj",
    ...readFileSync(nativeProperties, "utf8").split(/\r?\n/).filter(Boolean),
    "-c", "Release",
    "-r", rid,
    "-p:PublishProfile=DefaultContainer",
    "-p:GenerateNSwagClient=false",
    `-p:ContainerRepository=${repository}`,
    `-p:ContainerImageTags=${tag}`,
    "-p:ContainerRegistry=",
    "-nologo", "-v:q", "-clp:ErrorsOnly",
  ]);
}

/**
 * The generated TypeScript client is gitignored and derived from the API, so it is regenerated
 * whenever the API inputs moved since the last generation, and then hashed by content: an API
 * change that leaves the client byte-identical does not rebuild the web image.
 */
async function ensureClient(apiHash: string): Promise<string> {
  const generated = join(GENERATED_CLIENT, "generated");
  const stamp = existsSync(CLIENT_STAMP) ? readFileSync(CLIENT_STAMP, "utf8").trim() : "";
  if (stamp !== apiHash || !existsSync(generated) || !existsSync(CLIENT_PACKAGE_SRC)) {
    console.log("[e2e] regenerating the API client for the web image");
    await mustRun("dotnet", [
      "build", "src/API/Nocturne.API/Nocturne.API.csproj",
      "-c", "Release", "-p:GenerateNSwagClient=true", "-nologo", "-v:q", "-clp:ErrorsOnly",
    ]);
    mkdirSync(dirname(CLIENT_STAMP), { recursive: true });
    writeFileSync(CLIENT_STAMP, apiHash);
  }
  const hash = createHash("sha256");
  const files = [join(GENERATED_CLIENT, "api-client.generated.ts"), ...listFiles(generated), ...listFiles(CLIENT_PACKAGE_SRC)].sort();
  for (const file of files) {
    if (!existsSync(file)) continue;
    hash.update(file.slice(REPO_ROOT.length));
    hash.update(readFileSync(file));
  }
  return hash.digest("hex").slice(0, 16);
}

function listFiles(dir: string): string[] {
  if (!existsSync(dir)) return [];
  return readdirSync(dir, { withFileTypes: true, recursive: true })
    .filter((d) => d.isFile())
    .map((d) => join(d.parentPath, d.name));
}

/**
 * The web image from Dockerfile.web, which bakes in the generated client. E2E_BUILDX_CACHE
 * (e.g. `type=gha,scope=e2e-web`) adds a buildx layer cache, which CI uses, and
 * E2E_BUILDX_CACHE_READ_ONLY reads it without writing it.
 */
async function buildWeb(ref: string) {
  const cache = process.env.E2E_BUILDX_CACHE;
  const cacheArgs = cache ? ["--cache-from", cache] : [];
  if (cache && !process.env.E2E_BUILDX_CACHE_READ_ONLY) cacheArgs.push("--cache-to", `${cache},mode=max`);
  await mustRun("docker", ["buildx", "build", "--load", "-f", "Dockerfile.web", "-t", ref, ...cacheArgs, "."]);
}

async function ensureImage(name: keyof Images, ref: string, build: (ref: string) => Promise<void>, force: boolean) {
  if (!force && imageExists(ref)) {
    console.log(`[e2e] ${ref} is current, not rebuilding`);
  } else {
    console.log(`[e2e] building ${ref}`);
    const started = Date.now();
    await build(ref);
    console.log(`[e2e] built ${ref} in ${Math.round((Date.now() - started) / 1000)}s`);
  }
  await mustRun("docker", ["tag", ref, `nocturne-${name}:e2e`]);
  pruneStale(name, ref);
}

/**
 * Builds whichever image is missing for the current inputs and points the stable `:e2e` tags at
 * the result. With nothing changed this costs a few `git` calls and two `docker image inspect`s.
 *
 * The client build and the RID-specific API publish share the API's obj and restore state, so the
 * client comes first; the API publish and the web image build then run side by side.
 */
export async function ensureImages(opts: { force?: boolean; only?: keyof Images } = {}): Promise<Images> {
  const apiHash = inputsHash(API_INPUTS);
  const api = () => ensureImage("api", `nocturne-api:e2e-${apiHash}`, buildApi, !!opts.force);
  if (opts.only === "api") {
    await api();
  } else {
    const webHash = inputsHash(WEB_INPUTS, await ensureClient(apiHash));
    const web = ensureImage("web", `nocturne-web:e2e-${webHash}`, buildWeb, !!opts.force);
    // Settled, not raced: a failure still waits for the other build rather than orphaning it.
    const results = await Promise.allSettled([opts.only === "web" ? undefined : api(), web]);
    const failed = results.find((r) => r.status === "rejected");
    if (failed) throw failed.reason;
  }
  return { api: "nocturne-api:e2e", web: "nocturne-web:e2e" };
}

/** Drops earlier content-tagged builds so each rebuild does not leave a GB behind. */
function pruneStale(name: keyof Images, keep: string) {
  const tags = capture("docker", ["image", "ls", `nocturne-${name}`, "--format", "{{.Repository}}:{{.Tag}}"])
    .split("\n")
    .filter((t) => t.startsWith(`nocturne-${name}:e2e-`) && t !== keep);
  if (tags.length > 0) spawnSync("docker", ["image", "rm", ...tags], { env, stdio: "ignore" });
}

export async function waitFor(url: string, timeoutMs: number, init?: RequestInit): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = "";
  while (Date.now() < deadline) {
    try {
      const res = await fetch(url, init);
      if (res.ok) return;
      last = `HTTP ${res.status}`;
    } catch (err) {
      last = String(err);
    }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`${url} not ready after ${timeoutMs}ms (${last})`);
}
