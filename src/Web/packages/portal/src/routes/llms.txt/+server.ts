import { SITE_URL } from '#lib/config.js';
import { llmsTxt } from '#lib/llms.js';
import { SKILLS } from '#lib/skills/catalogue.js';
import type { RequestHandler } from './$types';

export const prerender = true;

const PATH = '/llms.txt';

/** The base path comes from this URL: `resolve()` gives a relative path while prerendering. */
export const GET: RequestHandler = ({ url }) =>
  new Response(llmsTxt(`${SITE_URL}${url.pathname.slice(0, -PATH.length)}`, SKILLS), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
