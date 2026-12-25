import { error } from "@sveltejs/kit";
import { SKILLS } from "#lib/skills/catalogue.js";
import { zip } from "#lib/skills/zip.js";
import type { EntryGenerator, RequestHandler } from "./$types";

export const prerender = true;

export const entries: EntryGenerator = () => SKILLS.map((skill) => ({ name: skill.name }));

/** The skill folder at the root of the archive, as claude.ai's skill upload takes it. */
export const GET: RequestHandler = ({ params }) => {
  const skill = SKILLS.find((candidate) => candidate.name === params.name);
  if (!skill) error(404, `No skill named ${params.name}`);
  const archive = zip([
    { path: `${skill.name}/`, data: new Uint8Array() },
    { path: `${skill.name}/SKILL.md`, data: new TextEncoder().encode(skill.source) },
  ]);
  return new Response(archive, { headers: { "Content-Type": "application/zip" } });
};
