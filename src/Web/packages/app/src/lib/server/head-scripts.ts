import { createInitialModeExpression } from "mode-watcher";
import prefetchInitialReads from "#lib/stores/initial-reads.prefetch.js?raw";

const THEME = "%nocturne.theme%";
const INITIAL_READS = "%nocturne.initialReads%";

/**
 * Writes the source of app.html's placeholder scripts. A component cannot read SvelteKit's nonce,
 * so an inline script it renders is one the content security policy refuses: such a script belongs
 * in app.html. Never put the nonce on markup that is already rendered, because an injected script
 * would get it too.
 *
 * The placeholders stand before `%sveltekit.head%`, so the first match is always app.html's own.
 */
export function fillHeadScripts(
  html: string,
  { prefetchInitialReads: prefetch, isShareHost }: App.Locals
): string {
  const initialReads = prefetch
    ? `${isShareHost ? "window.__nocturneShareHost=true;" : ""}${prefetchInitialReads}`
    : "";
  return html
    .replace(THEME, () => createInitialModeExpression())
    .replace(INITIAL_READS, () => initialReads);
}
