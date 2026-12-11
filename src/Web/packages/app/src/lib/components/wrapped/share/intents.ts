// The web pages other sites open to post a link. Every value a link carries is encoded here; a
// Mastodon server is only ever a bare host name the person typed and this module checked.

export type SharePlatform =
  | "x"
  | "bluesky"
  | "threads"
  | "facebook"
  | "reddit"
  | "whatsapp"
  | "telegram"
  | "linkedin"
  | "mastodon";

export interface PlatformIntent {
  platform: SharePlatform;
  /** The site's own name, which is not translated. */
  name: string;
  href: string;
}

const e = encodeURIComponent;

/** The intent pages that take no server name, in the order the dialog shows them. */
const INTENTS: readonly {
  platform: Exclude<SharePlatform, "mastodon">;
  name: string;
  href: (url: string, text: string) => string;
}[] = [
  {
    platform: "x",
    name: "X",
    href: (u, t) => `https://x.com/intent/post?text=${e(t)}&url=${e(u)}`,
  },
  {
    platform: "bluesky",
    name: "Bluesky",
    href: (u, t) => `https://bsky.app/intent/compose?text=${e(`${t} ${u}`)}`,
  },
  {
    platform: "threads",
    name: "Threads",
    href: (u, t) => `https://www.threads.com/intent/post?text=${e(t)}&url=${e(u)}`,
  },
  {
    platform: "facebook",
    name: "Facebook",
    href: (u) => `https://www.facebook.com/sharer/sharer.php?u=${e(u)}`,
  },
  {
    platform: "reddit",
    name: "Reddit",
    href: (u, t) => `https://www.reddit.com/submit?url=${e(u)}&title=${e(t)}`,
  },
  {
    platform: "whatsapp",
    name: "WhatsApp",
    href: (u, t) => `https://wa.me/?text=${e(t)}%20${e(u)}`,
  },
  {
    platform: "telegram",
    name: "Telegram",
    href: (u, t) => `https://t.me/share/url?url=${e(u)}&text=${e(t)}`,
  },
  {
    platform: "linkedin",
    name: "LinkedIn",
    href: (u) => `https://www.linkedin.com/sharing/share-offsite/?url=${e(u)}`,
  },
];

/** The intent links for `url` and its words `text`, Mastodon apart. */
export function platformIntents(url: string, text: string): PlatformIntent[] {
  return INTENTS.map(({ platform, name, href }) => ({ platform, name, href: href(url, text) }));
}

/**
 * A DNS host name of two labels or more, each 1 to 63 letters, digits or hyphens that neither
 * starts nor ends with a hyphen. No scheme, user, port, path, query or fragment can pass.
 */
const HOST =
  // eslint-disable-next-line security/detect-unsafe-regex -- linear: each repetition ends with a literal ".", and the lookahead caps the length.
  /^(?=.{4,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?$/;

/** The Mastodon server `input` names as a bare host name, in lower case, or null for anything else. */
export function mastodonHost(input: string): string | null {
  const host = input.trim().toLowerCase();
  return HOST.test(host) ? host : null;
}

/** The share page of the Mastodon server `host`, or null when `host` is not a bare host name. */
export function mastodonIntent(host: string, url: string, text: string): PlatformIntent | null {
  const checked = mastodonHost(host);
  if (!checked) return null;
  return {
    platform: "mastodon",
    name: "Mastodon",
    href: `https://${checked}/share?text=${e(text)}%20${e(url)}`,
  };
}

/** Where the browser keeps the person's Mastodon server, so it is asked for once. */
export const MASTODON_HOST_KEY = "nocturne.wrapped.mastodon-host";

/**
 * The browser's storage, read through a getter: where storage is blocked (a sandboxed frame, some
 * private modes) reading `localStorage` itself throws a SecurityError.
 */
export type StorageOf<K extends keyof Storage> = () => Pick<Storage, K> | undefined;

/** The Mastodon server this browser keeps, when what it holds is still a bare host name. */
export function savedMastodonHost(storage: StorageOf<"getItem">): string | null {
  try {
    const saved = storage()?.getItem(MASTODON_HOST_KEY);
    return saved ? mastodonHost(saved) : null;
  } catch (err) {
    if (err instanceof DOMException) return null;
    throw err;
  }
}

/**
 * Keeps `host` for next time, when it is a bare host name; a browser that refuses storage keeps
 * nothing.
 */
export function saveMastodonHost(storage: StorageOf<"setItem">, host: string): string | null {
  const checked = mastodonHost(host);
  if (!checked) return null;
  try {
    storage()?.setItem(MASTODON_HOST_KEY, checked);
  } catch (err) {
    if (!(err instanceof DOMException)) throw err;
  }
  return checked;
}
