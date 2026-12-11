import { openServerPage } from "./notification-actions";
import { readDisplay } from "./settings";
import { applyTheme, storeTileColours } from "./theme";

/**
 * Sets up an extension page: the person's theme (and the toolbar icon's colours from it), and
 * links opening in a tab (the site's own tab when it has one), since following one inside the
 * popup would replace it.
 */
export async function preparePage(): Promise<void> {
  applyTheme(await readDisplay());
  await storeTileColours();

  document.addEventListener("click", (event) => {
    const anchor = event.target instanceof Element ? event.target.closest("a[href]") : null;
    if (!(anchor instanceof HTMLAnchorElement) || !/^https?:/.test(anchor.href)) return;
    event.preventDefault();
    void openServerPage(anchor.href);
  });
}
