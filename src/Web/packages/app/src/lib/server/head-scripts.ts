import { createInitialModeExpression } from "mode-watcher";
import prefetchInitialReads from "#lib/stores/initial-reads.prefetch.js?raw";

const THEME = "%nocturne.theme%";
const INITIAL_READS = "%nocturne.initialReads%";
/** What InitialReadsPrefetch.svelte renders. */
const INITIAL_READS_WANTED = '<meta name="initial-reads"';

/**
 * Writes the source of app.html's placeholder scripts, which have the nonce the policy asks for
 * (content-security-policy.ts). Never put the nonce on markup that is already rendered: an injected
 * script would get it too.
 *
 * The placeholders stand before `%sveltekit.head%`, so the first match is always app.html's own.
 */
export function fillHeadScripts(
  html: string,
  { isShareHost }: Pick<App.Locals, "isShareHost">
): string {
  const wanted = html.slice(0, html.indexOf("</head>")).includes(INITIAL_READS_WANTED);
  const initialReads = wanted
    ? `${isShareHost ? "window.__nocturneShareHost=true;" : ""}${prefetchInitialReads}`
    : "";
  return html
    .replace(THEME, () => createInitialModeExpression())
    .replace(INITIAL_READS, () => initialReads);
}
