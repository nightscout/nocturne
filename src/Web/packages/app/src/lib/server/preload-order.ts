const MODULE_PRELOAD = /<link\b[^>]*\brel="modulepreload"[^>]*>/g;
/** The global that Kit's inline script, which starts the page, sets first. */
const KIT_GLOBAL = "__sveltekit_";

/**
 * Moves a document's modulepreloads from its head to the end of the rendered page. A page has some
 * hundreds of them, none is needed to paint, and in the head they fill the first round trip, so the
 * current reading comes a round trip later. `extra` joins them. HTML without the boot script stays
 * as it is.
 */
export function preloadsAfterContent(html: string, extra = ""): string {
  const headEnd = html.indexOf("</head>");
  const boot = html.lastIndexOf("<script", html.indexOf(KIT_GLOBAL));
  if (headEnd === -1 || boot < headEnd) return html;
  const head = html.slice(0, headEnd);
  const preloads = head.match(MODULE_PRELOAD) ?? [];
  return (
    head.replace(MODULE_PRELOAD, "") +
    html.slice(headEnd, boot) +
    preloads.join("") +
    extra +
    html.slice(boot)
  );
}
