import { describe, expect, it } from "vitest";
import {
  MASTODON_HOST_KEY,
  mastodonHost,
  mastodonIntent,
  platformIntents,
  saveMastodonHost,
  savedMastodonHost,
} from "./intents.js";

const url = "https://wrapped.nocturne.run/ABCDEFGH23456789";
/** Words with every character an intent must not let through raw. */
const text = `My 2026 in review & more? #1 50% "quoted" a+b=c/d`;

const hrefOf = (platform: string) =>
  platformIntents(url, text).find((i) => i.platform === platform)!.href;
const params = (href: string) => new URL(href).searchParams;

describe("platformIntents", () => {
  it("gives each site its intent page, in order", () => {
    expect(
      platformIntents(url, text).map((i) => [
        i.platform,
        new URL(i.href).origin + new URL(i.href).pathname,
      ])
    ).toEqual([
      ["x", "https://x.com/intent/post"],
      ["bluesky", "https://bsky.app/intent/compose"],
      ["threads", "https://www.threads.com/intent/post"],
      ["facebook", "https://www.facebook.com/sharer/sharer.php"],
      ["reddit", "https://www.reddit.com/submit"],
      ["whatsapp", "https://wa.me/"],
      ["telegram", "https://t.me/share/url"],
      ["linkedin", "https://www.linkedin.com/sharing/share-offsite/"],
    ]);
  });

  it("carries the words and the link each site takes, whole", () => {
    expect(Object.fromEntries(params(hrefOf("x")))).toEqual({ text, url });
    expect(Object.fromEntries(params(hrefOf("bluesky")))).toEqual({ text: `${text} ${url}` });
    expect(Object.fromEntries(params(hrefOf("threads")))).toEqual({ text, url });
    expect(Object.fromEntries(params(hrefOf("facebook")))).toEqual({ u: url });
    expect(Object.fromEntries(params(hrefOf("reddit")))).toEqual({ url, title: text });
    expect(Object.fromEntries(params(hrefOf("whatsapp")))).toEqual({ text: `${text} ${url}` });
    expect(Object.fromEntries(params(hrefOf("telegram")))).toEqual({ url, text });
    expect(Object.fromEntries(params(hrefOf("linkedin")))).toEqual({ url });
  });

  it("encodes every value, so no character of the words starts a new parameter", () => {
    for (const { href } of platformIntents(url, text)) {
      const query = href.slice(href.indexOf("?") + 1);
      for (const raw of [" ", "&", "#", '"', "?", "+", "="]) {
        const pairs = query.split("&").map((pair) => pair.slice(pair.indexOf("=") + 1));
        for (const value of pairs) expect(value, href).not.toContain(raw);
      }
    }
  });
});

describe("mastodonHost", () => {
  it.each([
    ["mastodon.social", "mastodon.social"],
    ["  Mastodon.Social  ", "mastodon.social"],
    ["fosstodon.org", "fosstodon.org"],
    ["social.example-host.co.uk", "social.example-host.co.uk"],
    ["xn--mstdon-gra.example", "xn--mstdon-gra.example"],
  ])("takes the bare host name %s", (input, host) => {
    expect(mastodonHost(input)).toBe(host);
  });

  it.each([
    "",
    "localhost",
    "https://mastodon.social",
    "mastodon.social/",
    "mastodon.social/share",
    "mastodon.social:443",
    "user@mastodon.social",
    "mastodon.social?x=1",
    "mastodon.social#x",
    "javascript:alert(1)",
    "-bad.example",
    "bad-.example",
    "bad..example",
    "mastodon .social",
    "mastodon.social\nevil.example",
    "127.0.0.1",
    "evil.example\\@good.example",
    `${"a".repeat(64)}.example`,
  ])("refuses %j", (input) => {
    expect(mastodonHost(input)).toBeNull();
  });
});

describe("mastodonIntent", () => {
  it("opens the server's share page with the words and the link", () => {
    const intent = mastodonIntent("mastodon.social", url, text)!;
    expect(new URL(intent.href).origin).toBe("https://mastodon.social");
    expect(new URL(intent.href).pathname).toBe("/share");
    expect(params(intent.href).get("text")).toBe(`${text} ${url}`);
  });

  it("makes no link for a server that is not a bare host name", () => {
    expect(mastodonIntent("evil.example/phish?", url, text)).toBeNull();
    expect(mastodonIntent("javascript:alert(1)", url, text)).toBeNull();
  });
});

describe("the saved Mastodon server", () => {
  const memory = () => {
    const items = new Map<string, string>();
    return {
      getItem: (key: string) => items.get(key) ?? null,
      setItem: (key: string, value: string) => void items.set(key, value),
      items,
    };
  };

  it("keeps a checked host name and reads it back", () => {
    const storage = memory();
    expect(saveMastodonHost(() => storage, " Fosstodon.org ")).toBe("fosstodon.org");
    expect(storage.items.get(MASTODON_HOST_KEY)).toBe("fosstodon.org");
    expect(savedMastodonHost(() => storage)).toBe("fosstodon.org");
  });

  it("keeps nothing that is not a host name", () => {
    const storage = memory();
    expect(saveMastodonHost(() => storage, "https://evil.example/")).toBeNull();
    expect(storage.items.size).toBe(0);
  });

  it("ignores a stored value that is not a host name", () => {
    const storage = memory();
    storage.items.set(MASTODON_HOST_KEY, "javascript:alert(1)");
    expect(savedMastodonHost(() => storage)).toBeNull();
  });

  it("reads nothing where the browser refuses storage", () => {
    const refused = {
      getItem: () => {
        throw new DOMException("denied", "SecurityError");
      },
      setItem: () => {
        throw new DOMException("denied", "SecurityError");
      },
    };
    expect(savedMastodonHost(() => refused)).toBeNull();
    expect(saveMastodonHost(() => refused, "mastodon.social")).toBe("mastodon.social");
  });

  it("reads nothing where reaching the storage itself throws", () => {
    const blocked = () => {
      throw new DOMException("denied", "SecurityError");
    };
    expect(savedMastodonHost(blocked)).toBeNull();
    expect(saveMastodonHost(blocked, "mastodon.social")).toBe("mastodon.social");
  });
});
