import { createHash } from "node:crypto";
import { skillPath, type AgentSkill } from "./catalogue.js";

/**
 * The `$schema` of version 0.2.0 of the Agent Skills Discovery RFC
 * (https://github.com/cloudflare/agent-skills-discovery-rfc). Clients refuse an index whose
 * `$schema` they do not know, so this names the version the index is written to, not a URL that
 * must resolve.
 */
export const DISCOVERY_SCHEMA = "https://schemas.agentskills.io/discovery/0.2.0/schema.json";

export interface DiscoveryEntry {
  name: string;
  type: "skill-md";
  description: string;
  url: string;
  digest: `sha256:${string}`;
}

export interface DiscoveryIndex {
  $schema: typeof DISCOVERY_SCHEMA;
  skills: DiscoveryEntry[];
}

/** The SHA-256 of the bytes served for `source`, which clients check before they use a skill. */
export function digestOf(source: string): `sha256:${string}` {
  return `sha256:${createHash("sha256").update(source, "utf8").digest("hex")}`;
}

/** `/.well-known/agent-skills/index.json` for a site served under `base`. */
export function discoveryIndex(skills: AgentSkill[], base: string): DiscoveryIndex {
  return {
    $schema: DISCOVERY_SCHEMA,
    skills: skills.map((skill) => ({
      name: skill.name,
      type: "skill-md",
      description: skill.description,
      url: `${base}${skillPath(skill.name)}`,
      digest: digestOf(skill.source),
    })),
  };
}
