import type { Handle } from "@sveltejs/kit/hooks";
import { runWithLocale, loadLocales } from "wuchale/load-utils/server";
import * as main from "../../../locales/main.loader.server.svelte.js";
import * as js from "../../../locales/js.loader.server.js";
import { locales } from "../../../locales/data.js";

// The portal is fully prerendered, so this hook only runs at build time.
// Without loaded catalogs the wuchale runtime cannot resolve any message
// during prerender. Pin the source locale for deterministic prerendered
// HTML; the client applies the visitor's locale at runtime (+layout.ts).
// The awaits are load-bearing for the reason the app hook gives.
await loadLocales(main.key, main.loadCount, main.loadCatalog, locales);
await loadLocales(js.key, js.loadCount, js.loadCatalog, locales);

/**
 * GitHub Pages answers an unknown address with `404.html`, which adapter-static makes from the bare
 * app shell: no layout runs, so `Seo.svelte` does not mark it.
 */
function markFallback({ html }: { html: string }): string {
  return html.includes("<title>")
    ? html
    : html.replace(
        "</head>",
        '<title>Page not found · Nocturne</title><meta name="robots" content="noindex" /></head>'
      );
}

export const handle: Handle = async ({ event, resolve }) =>
  await runWithLocale("en", () => resolve(event, { transformPageChunk: markFallback }));
