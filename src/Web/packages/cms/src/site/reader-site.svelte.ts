import { tick } from "svelte";
import {
  isSiteAddress,
  normaliseSite,
  siteRefusal,
  siteUrl,
  type SiteLinkMedium,
  type SiteRefusal,
} from "./address.js";

export interface ReaderSiteOptions {
  /** The domain shown until the reader gives theirs. */
  placeholder: string;
  /** Where the browser keeps the reader's domain. */
  storageKey: string;
  /** Every site is a subdomain of this, so the reader may give only the site's name. */
  baseDomain?: string;
  /** Names from the text of the docs. A reader who copied one has not given a domain. */
  examples?: readonly string[];
  /** Brings the field into view, e.g. by opening the menu that holds it. */
  reveal?: () => void;
}

/**
 * The address of the reader's own Nocturne site, which the docs put in links and commands. It is
 * kept in the browser's storage, so the docs stay a reference to that site on a later visit.
 */
export class ReaderSite {
  readonly placeholder: string;
  readonly baseDomain: string | undefined;
  readonly #examples: readonly string[];
  readonly #storageKey: string;
  readonly #reveal: (() => void) | undefined;

  input = $state("");
  /** The field the reader types in, so a page can send the reader to it. */
  field = $state<HTMLInputElement | null>(null);

  readonly domain: string;
  readonly valid: boolean;
  /** Why Nocturne cannot be there, see `siteRefusal`. */
  readonly refusal: SiteRefusal | undefined;
  /**
   * The domain without a port, once it is usable in a command, a DNS record or the configuration of
   * a proxy. The installers take no port.
   */
  readonly host: string | null;
  /** The domain with its port, for a link to the site. */
  readonly address: string | null;
  /** The reader gave a name from the text of the docs, see `examples`. */
  readonly isExample: boolean;
  /** The host, or the placeholder the docs show until the reader gives one. */
  readonly shown: string;
  /** The address, or the placeholder. */
  readonly shownAddress: string;
  /** {@link shown} with each dot as `[.]`, for a regular expression in a proxy's config. */
  readonly shownPattern: string;

  constructor(options: ReaderSiteOptions) {
    this.placeholder = options.placeholder;
    this.baseDomain = options.baseDomain;
    this.#examples = options.examples ?? [];
    this.#storageKey = options.storageKey;
    this.#reveal = options.reveal;
    // Declared here, not as field initialisers, which would run before the options are set.
    this.domain = $derived(normaliseSite(this.input, this.baseDomain));
    this.isExample = $derived(this.#fromDocs(this.domain.split(":")[0]));
    this.refusal = $derived(siteRefusal(this.input));
    this.valid = $derived(this.#usable(this.input));
    this.address = $derived(this.valid ? this.domain : null);
    this.host = $derived(this.address?.split(":")[0] ?? null);
    this.shownAddress = $derived(this.address ?? this.placeholder);
    this.shown = $derived(this.host ?? this.placeholder);
    this.shownPattern = $derived(this.shown.replaceAll(".", "[.]"));
  }

  /** Browser only. */
  start(): void {
    this.input = this.#read() ?? "";
  }

  set(value: string): void {
    this.input = value;
    const domain = normaliseSite(value, this.baseDomain);
    if (domain === "") this.#write(null);
    else if (this.#usable(value)) this.#write(domain);
  }

  clear(): void {
    this.input = "";
    this.#write(null);
  }

  /**
   * An address on the reader's site, or on the placeholder until they give one. Only the reader's
   * own site gets the UTM parameters.
   */
  url(path: string, medium: SiteLinkMedium, content: string): string {
    return this.address
      ? siteUrl(this.address, path, medium, content)
      : `https://${this.placeholder}${path.startsWith("/") ? path : `/${path}`}`;
  }

  /**
   * Brings the field into view and puts the cursor in it. Scrolling to it while a drawer slides in
   * would move the page under it, so the focus does not scroll.
   */
  async focus(): Promise<void> {
    this.#reveal?.();
    await tick();
    this.field?.focus({ preventScroll: true });
  }

  #usable(value: string): boolean {
    const domain = normaliseSite(value, this.baseDomain);
    return isSiteAddress(domain) && !siteRefusal(value) && !this.#fromDocs(domain.split(":")[0]);
  }

  #fromDocs(domain: string): boolean {
    return this.#examples.some((example) => domain === example || domain.endsWith(`.${example}`));
  }

  #read(): string | null {
    try {
      return localStorage.getItem(this.#storageKey);
    } catch {
      // Storage is blocked. The docs work without it for this page load.
      return null;
    }
  }

  #write(value: string | null): void {
    try {
      if (value === null) localStorage.removeItem(this.#storageKey);
      else localStorage.setItem(this.#storageKey, value);
    } catch {
      // See #read.
    }
  }
}
