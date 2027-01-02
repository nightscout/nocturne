import { error } from "@sveltejs/kit";
import { VIDEOS, watchPath } from "#lib/data/videos.js";
import { WATCH_PAGES, pagesWithVideo } from "#lib/seo/watch-pages.js";
import type { PageServerLoad } from "./$types";

export const prerender = true;

export const entries = () => Object.keys(VIDEOS).map((id) => ({ id }));

export const load: PageServerLoad = ({ params }) => {
  const sitePage = WATCH_PAGES.find(({ path }) => path === watchPath(params.id));
  if (!sitePage) error(404, `Video not found: ${params.id}`);
  return { id: params.id, sitePage, shownOn: pagesWithVideo(params.id) };
};
