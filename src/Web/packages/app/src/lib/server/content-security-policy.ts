import type { Config } from "@sveltejs/kit/vite";

/** Where browsers post violation reports: the web app's own client error receiver. */
export const CSP_REPORT_URI = "/api/otel/errors";

/**
 * The enforced policy, which SvelteKit sends with a nonce added to `script-src` for each script it
 * emits. Each directive holds only what the app is known to need: the realtime socket and the API
 * proxy share the page origin, so do the fonts, and the watercolour engine compiles wasm. The
 * translation editor reads its catalogs from GitHub (`TranslationsController.GetCatalogSource`).
 * Directives the app has no audited basis for are left out.
 *
 * What `script-src` refuses, and what to do in its place (inline-handler-guard.test.ts):
 *
 * - An inline script a component renders. A component cannot read SvelteKit's nonce, so the script
 *   goes in app.html, and head-scripts.ts writes it where its source is a module.
 * - An inline event handler, which no nonce allows. Svelte writes one into the server's HTML for
 *   `onload` and `onerror`, a spread or a `use:` on an element that loads something. Listen with
 *   `imageSettled`.
 */
const DIRECTIVES = {
  "script-src": ["self", "wasm-unsafe-eval"],
  "object-src": ["none"],
  "base-uri": ["self"],
  "connect-src": ["self", "https://raw.githubusercontent.com"],
  "font-src": ["self"],
  "report-uri": [CSP_REPORT_URI],
} satisfies NonNullable<NonNullable<Config["csp"]>["directives"]>;

/** The `kit.csp` option. */
export const KIT_CSP = { mode: "auto", directives: DIRECTIVES } as const;

/** `policy` without the directive that has the browser post its violations to the app. */
export function withoutReports(policy: string): string {
  return policy
    .split(";")
    .map((directive) => directive.trim())
    .filter((directive) => !/^report-uri(\s|$)/.test(directive))
    .join("; ");
}
