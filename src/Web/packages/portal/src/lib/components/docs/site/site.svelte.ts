import { ReaderSite } from "@nocturne/cms/site";
import { SITE_PLACEHOLDER } from "./site-address.js";

// The key the installation guides stored the domain under, kept so a reader who gave it there
// still has it.
// @wc-ignore
const STORAGE_KEY = "nocturne-docs:install-domain";

/** The docs menu, a drawer below the lg breakpoint. */
export class DocsMenu {
  open = $state(false);
}

/** The reader's site, whose field is in the docs menu. */
export function createDocsSite(menu: DocsMenu): ReaderSite {
  return new ReaderSite({
    placeholder: SITE_PLACEHOLDER,
    storageKey: STORAGE_KEY,
    // The help for DuckDNS has it.
    // @wc-ignore
    examples: ["yourname.duckdns.org"],
    reveal: () => {
      menu.open = true;
    },
  });
}

export const docsMenu = new DocsMenu();
export const docsSite = createDocsSite(docsMenu);
