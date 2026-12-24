/**
 * The agent skills kept in the repository's `skills/` folder, which the docs site publishes at
 * `/.well-known/agent-skills/` (see `discovery.ts`) and lists on `/docs/ai-skills`.
 */
const sources = import.meta.glob<string>("../../../../../../../skills/*/SKILL.md", {
  query: "?raw",
  import: "default",
  eager: true,
});

export interface AgentSkill {
  /** The folder name, which the specification requires the frontmatter `name` to equal. */
  folder: string;
  name: string;
  description: string;
  /** The whole file, frontmatter included, exactly as served. */
  source: string;
}

/**
 * The top-level `key: value` lines of a SKILL.md frontmatter block. Nested maps (`metadata`) are
 * skipped; the official validator checks the YAML itself.
 */
export function frontmatter(source: string): Record<string, string> {
  const block = source.match(/^---\r?\n([\s\S]*?)\r?\n---\r?\n/);
  if (!block) return {};
  const fields: Record<string, string> = {};
  for (const line of block[1].split(/\r?\n/)) {
    const field = line.match(/^([a-z][a-z-]*):[ \t]*(.*)$/);
    if (!field) continue;
    fields[field[1]] = field[2].trim().replace(/^(["'])(.*)\1$/, "$2");
  }
  return fields;
}

function folderOf(path: string): string {
  const parts = path.split("/");
  return parts[parts.length - 2];
}

export const SKILLS: AgentSkill[] = Object.entries(sources)
  .map(([path, source]) => {
    const fields = frontmatter(source);
    return {
      folder: folderOf(path),
      name: fields.name ?? "",
      description: fields.description ?? "",
      source,
    };
  })
  .sort((a, b) => a.name.localeCompare(b.name));

/** Where a skill's SKILL.md is served, below the site's base path. */
export function skillPath(name: string): `/${string}` {
  return `/.well-known/agent-skills/${name}/SKILL.md`;
}

/** Where a skill's ZIP for claude.ai is served, below the site's base path. */
export function skillArchivePath(name: string): `/${string}` {
  return `/skills/${name}.zip`;
}
