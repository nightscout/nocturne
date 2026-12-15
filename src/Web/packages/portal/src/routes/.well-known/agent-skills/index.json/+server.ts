import { json } from '@sveltejs/kit';
import { SKILLS } from '#lib/skills/catalogue.js';
import { discoveryIndex } from '#lib/skills/discovery.js';
import type { RequestHandler } from './$types';

export const prerender = true;

const PATH = '/.well-known/agent-skills/index.json';

/** The base path comes from this URL: `resolve()` gives a relative path while prerendering. */
export const GET: RequestHandler = ({ url }) =>
  json(discoveryIndex(SKILLS, url.pathname.slice(0, -PATH.length)));
