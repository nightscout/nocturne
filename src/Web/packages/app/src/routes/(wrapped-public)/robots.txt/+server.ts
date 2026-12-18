import type { RequestHandler } from "./$types";

/**
 * Link-preview crawlers obey Disallow, so the wrapped host allows them all; its pages and images
 * keep out of search with noindex instead.
 */
export const GET: RequestHandler = () =>
  new Response("User-agent: *\nAllow: /\n", {
    headers: {
      "content-type": "text/plain; charset=utf-8",
      "cache-control": "public, max-age=3600",
    },
  });
