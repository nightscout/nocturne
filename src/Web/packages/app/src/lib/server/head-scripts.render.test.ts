import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import InitialReadsPrefetch from "#lib/components/layout/InitialReadsPrefetch.svelte";
import { fillHeadScripts } from "./head-scripts";

const appHtml = readFileSync(new URL("../../app.html", import.meta.url), "utf8");

/** The document with its head scripts filled, whose layout renders InitialReadsPrefetch or does not. */
function documentOf({
  enabled,
  isShareHost = false,
}: {
  enabled?: boolean;
  isShareHost?: boolean;
}) {
  const head =
    enabled === undefined ? "" : render(InitialReadsPrefetch, { props: { enabled } }).head;
  return fillHeadScripts(
    appHtml.replace("%sveltekit.head%", () => head),
    { isShareHost }
  );
}
const member = { enabled: true };
const share = { enabled: true, isShareHost: true };
const outsideTheShell = {};

/** The scripts of a page, in document order. */
function scriptsOf(html: string): { tag: string; source: string }[] {
  return html
    .split("<script")
    .slice(1)
    .map((rest) => {
      const tagEnd = rest.indexOf(">") + 1;
      return {
        tag: `<script${rest.slice(0, tagEnd)}`,
        source: rest.slice(tagEnd, rest.indexOf("</script>")).trim(),
      };
    });
}

/** The classes and color scheme the theme script gives a dark page on this device. */
function themeOn({ stored, prefersLight }: { stored?: string; prefersLight: boolean }) {
  const classes = new Set(["dark"]);
  const root = {
    classList: {
      add: (...names: string[]) => names.forEach((name) => classes.add(name)),
      remove: (...names: string[]) => names.forEach((name) => classes.delete(name)),
    },
    style: { colorScheme: "" },
    setAttribute: () => {},
  };
  runInNewContext(scriptsOf(documentOf(outsideTheShell))[0]!.source, {
    document: { documentElement: root },
    window: { matchMedia: () => ({ matches: prefersLight }) },
    localStorage: {
      getItem: (key: string) => (key === "mode-watcher-mode" ? (stored ?? null) : null),
      setItem: () => {},
    },
  });
  return { dark: classes.has("dark"), colorScheme: root.style.colorScheme };
}

describe("fillHeadScripts", () => {
  it("gives every inline script of the document SvelteKit's nonce", () => {
    const scripts = scriptsOf(documentOf(member));

    expect(scripts).toHaveLength(3);
    for (const { tag } of scripts) expect(tag).toBe('<script nonce="%sveltekit.nonce%">');
  });

  it("leaves no placeholder in the document", () => {
    for (const page of [member, share, outsideTheShell]) {
      expect(documentOf(page)).not.toContain("%nocturne.");
    }
  });

  it.each([
    [{ prefersLight: true }, { dark: false, colorScheme: "light" }],
    [{ prefersLight: false }, { dark: true, colorScheme: "dark" }],
    [
      { stored: "dark", prefersLight: true },
      { dark: true, colorScheme: "dark" },
    ],
    [
      { stored: "light", prefersLight: false },
      { dark: false, colorScheme: "light" },
    ],
  ])("sets the theme of a device with %o", (device, theme) => {
    expect(themeOn(device)).toEqual(theme);
  });

  it("starts the initial reads for a viewer of realtime data, and for nobody else", () => {
    expect(scriptsOf(documentOf(member))[1]!.source).toContain("window.__nocturneInitialReads =");
    for (const page of [{ enabled: false }, outsideTheShell]) {
      expect(scriptsOf(documentOf(page))[1]!.source).toBe("");
    }
  });

  it("tells the initial reads that they run on a share host, and otherwise does not", () => {
    const readsOf = (page: Parameters<typeof documentOf>[0]) =>
      scriptsOf(documentOf(page))[1]!.source.startsWith("window.__nocturneShareHost=true;");

    expect(readsOf(share)).toBe(true);
    expect(readsOf(member)).toBe(false);
  });

  it("writes into its own placeholders, not into the same text further down the page", () => {
    const note = "<p>%nocturne.theme% %nocturne.initialReads%</p>";
    expect(
      fillHeadScripts(appHtml.replace("%sveltekit.body%", note), { isShareHost: false })
    ).toContain(note);
  });
});
