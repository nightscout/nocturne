import { error } from "@sveltejs/kit";
import { getPublicLink } from "#lib/api/generated/wrappedPublics.generated.remote.js";
import { getOriginalProto } from "#lib/server/request-host.js";
import { WRAPPED_HOST_LABEL } from "#lib/wrapped-host.js";
import { playableLink } from "#lib/components/wrapped/public/public-link.js";
import type { PageServerLoad } from "./$types";

/**
 * The published snapshot, with the absolute addresses its link preview names. A load rather than
 * a query in the page, so the page's caching headers can be set and an unknown link answers 404.
 * The origin comes from BASE_DOMAIN, not the forwarded host, so a crafted header cannot point a
 * cached preview at another site. An unknown, expired or deleted token, and a snapshot this player
 * cannot read, all show the same page.
 */
export const load: PageServerLoad = async ({ params, request, setHeaders }) => {
  const playable = playableLink(await getPublicLink(params.token));
  if (!playable) error(404, "Not found");

  setHeaders({
    "cache-control": "public, max-age=60",
    "x-robots-tag": "noindex, nofollow, noarchive",
    "referrer-policy": "no-referrer",
  });

  const scheme = getOriginalProto(request) === "http" ? "http" : "https";
  const origin = `${scheme}://${WRAPPED_HOST_LABEL}.${process.env.BASE_DOMAIN ?? ""}`;
  return {
    link: playable,
    token: params.token,
    pageUrl: `${origin}/${params.token}`,
    previewUrl: `${origin}/${params.token}/preview.png`,
  };
};
