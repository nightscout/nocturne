import { browser } from "$app/env";
import { readGoalsFirst } from "#lib/components/goals/goals-first-read.js";

/**
 * The server waits for the goals and the first chart, so its render holds them. The browser's
 * queries read their own. The layout comes first: a page's load starts with its layout's, and a
 * read made before the layout sends the reader to sign in or to setup writes a read-audit row for a
 * page nobody saw.
 */
export const load = async ({ parent }: { parent: () => Promise<unknown> }) => {
  if (browser) return { first: undefined };
  await parent();
  return { first: await readGoalsFirst() };
};
