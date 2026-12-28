import { error } from "@sveltejs/kit";
import { SKILLS } from "#lib/skills/catalogue.js";
import type { EntryGenerator, RequestHandler } from "./$types";

export const prerender = true;

export const entries: EntryGenerator = () => SKILLS.map((skill) => ({ name: skill.name }));

export const GET: RequestHandler = ({ params }) => {
  const skill = SKILLS.find((candidate) => candidate.name === params.name);
  if (!skill) error(404, `No skill named ${params.name}`);
  return new Response(skill.source, {
    headers: { "Content-Type": "text/markdown; charset=utf-8" },
  });
};
