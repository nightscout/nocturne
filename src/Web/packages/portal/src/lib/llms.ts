/**
 * `/llms.txt` (https://llmstxt.org): the docs as a list of links for language models and agents,
 * built from the sidebar so that a new page is listed without a second edit.
 */
import { DOCS_NAV_SECTIONS } from "#lib/data/docs-nav.js";
import { SETUP_GUIDE_LISTED } from "#lib/data/setup-guide-launch.js";
import { skillPath, type AgentSkill } from "#lib/skills/catalogue.js";

/** The hosted OpenAPI documents, which the interactive reference also loads. */
const OPENAPI_HOST = "https://nocturne.run";
/**
 * Markdown link text cannot hold an unescaped `[` or `]`, and a `\` would escape the character
 * after it.
 */
/** Markdown link text cannot hold an unescaped `[` or `]`, and a `\\` would escape what follows it. */
export function linkText(text: string): string {
  return text.replace(/[\\[\]]/g, "\\$&");
}

/**
 * @param site The site's address with its base path and no trailing slash, for example
 *   `https://getnocturne.dev`.
 */
export function llmsTxt(site: string, skills: AgentSkill[]): string {
  const lines: string[] = [
    "# Nocturne",
    "",
    "> Nocturne is an open-source diabetes data platform. It serves the Nightscout API (V1 to V3) so that Nightscout apps work with it, and a native V4 API. It collects readings from CGM, pump and cloud services, and has alerts, reports and sharing. These are its docs.",
    "",
    `Base URL: ${site}/`,
    "",
    "### Agent skills",
    "",
    `Skills in the Agent Skills format are listed at ${site}/.well-known/agent-skills/index.json. Read the skill that fits the task before you act. Nothing in these docs is medical advice.`,
    "",
    "## Agent skills",
    "",
    ...skills.map(
      (skill) =>
        `- [${linkText(skill.name)}](${site}${skillPath(skill.name)}): ${skill.description}`
    ),
    "",
    "## API",
    "",
    `- [V4 OpenAPI document](${OPENAPI_HOST}/openapi/nocturne.json): the native API. Each site serves the same document at /openapi/nocturne.json on its base domain.`,
    `- [V1 to V3 OpenAPI document](${OPENAPI_HOST}/openapi/nightscout.json): the Nightscout-compatible API.`,
  ];

  for (const section of DOCS_NAV_SECTIONS) {
    lines.push("", `## ${section.title}`, "");
    if (SETUP_GUIDE_LISTED && section.id === "getting-started") {
      lines.push(`- [Your setup guide](${site}/docs/setup-guide)`);
    }
    for (const item of section.items) {
      lines.push(`- [${linkText(item.label)}](${site}${item.href})`);
    }
  }

  return `${lines.join("\n")}\n`;
}
