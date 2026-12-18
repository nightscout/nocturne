import { tick } from "svelte";
import {
    isDomain,
    normaliseSite,
    SITE_PLACEHOLDER,
    siteUrl,
    type SiteLinkMedium,
} from "./site-address.js";

// The key the installation guides stored the domain under, kept so a reader who gave it there
// still has it.
// @wc-ignore
const STORAGE_KEY = "nocturne-docs:install-domain";

function readStorage(): string | null {
    try {
        return localStorage.getItem(STORAGE_KEY);
    } catch {
        // Storage is blocked. The docs work without it for this page load.
        return null;
    }
}

function writeStorage(value: string | null): void {
    try {
        if (value === null) localStorage.removeItem(STORAGE_KEY);
        else localStorage.setItem(STORAGE_KEY, value);
    } catch {
        // See readStorage.
    }
}

/** The docs menu, a drawer below the lg breakpoint. */
export class DocsMenu {
    open = $state(false);
}

/**
 * The address of the reader's own Nocturne site, which the docs put in links and commands. It is
 * kept in the browser's storage, so the docs stay a reference to that site on a later visit.
 */
export class DocsSite {
    readonly #menu: DocsMenu;

    input = $state("");
    /** The field in the docs menu, so a page can send the reader to it. */
    field = $state<HTMLInputElement | null>(null);

    readonly domain = $derived(normaliseSite(this.input));
    readonly valid = $derived(isDomain(this.domain));
    /** The domain once it is usable in an address or a command. */
    readonly host = $derived(this.valid ? this.domain : null);
    /** The host, or the placeholder the docs show until the reader gives one. */
    readonly shown = $derived(this.host ?? SITE_PLACEHOLDER);
    /** {@link shown} with each dot as `[.]`, for a regular expression in a proxy's config. */
    readonly shownPattern = $derived(this.shown.replaceAll(".", "[.]"));

    constructor(menu: DocsMenu) {
        this.#menu = menu;
    }

    /** Browser only. */
    start(): void {
        this.input = readStorage() ?? "";
    }

    set(value: string): void {
        this.input = value;
        const domain = normaliseSite(value);
        if (domain === "") writeStorage(null);
        else if (isDomain(domain)) writeStorage(domain);
    }

    clear(): void {
        this.input = "";
        writeStorage(null);
    }

    /**
     * An address on the reader's site, or on the placeholder until they give one. Only the
     * reader's own site gets the UTM parameters.
     */
    url(path: string, medium: SiteLinkMedium, content: string): string {
        return this.host
            ? siteUrl(this.host, path, medium, content)
            : `https://${SITE_PLACEHOLDER}${path.startsWith("/") ? path : `/${path}`}`;
    }

    /**
     * Opens the docs menu where it is a drawer, and puts the cursor in the field. The field is in
     * view either way, and scrolling to it while the drawer slides in would move the page under it.
     */
    async focus(): Promise<void> {
        this.#menu.open = true;
        await tick();
        this.field?.focus({ preventScroll: true });
    }
}

export const docsMenu = new DocsMenu();
export const docsSite = new DocsSite(docsMenu);
