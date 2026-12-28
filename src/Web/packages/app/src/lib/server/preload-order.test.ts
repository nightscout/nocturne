import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { preloadsAfterContent } from "./preload-order";

const preload = (name: string) => `<link href="./_app/${name}.js" rel="modulepreload">`;
const CSS = '<link href="./_app/0.css" rel="stylesheet">';
const BOOT = '<script nonce="abc">\n\t\t\t\t{\n\t\t\t\t\t__sveltekit_17qw8im = {};}</script>';
const page = (head: string, body: string) => `<head>${head}</head><body>${body}</body>`;

describe("preloadsAfterContent", () => {
  it("moves the modulepreloads between the page and the script that starts it", () => {
    const html = page(`${preload("a")}${CSS}${preload("b")}`, `<main>104</main>${BOOT}`);

    expect(preloadsAfterContent(html)).toBe(
      page(CSS, `<main>104</main>${preload("a")}${preload("b")}${BOOT}`)
    );
  });

  it("puts the extra preload after the page's own", () => {
    const html = page(preload("a"), `<main>104</main>${BOOT}`);
    expect(preloadsAfterContent(html, preload("strings"))).toBe(
      page("", `<main>104</main>${preload("a")}${preload("strings")}${BOOT}`)
    );
  });

  it.each([
    ["a page that starts no script", page(preload("a"), "<main>104</main>")],
    ["a page with no preloads", page(CSS, BOOT)],
    ["a later chunk of a streamed page", "<script>__sveltekit_17qw8im.resolve(1)</script>"],
  ])("leaves %s as it is", (_name, html) => {
    expect(preloadsAfterContent(html)).toBe(html);
  });

  it("knows the global Kit's script sets", () => {
    const kit = new URL("../../../node_modules/@sveltejs/kit/src/", import.meta.url);

    expect(readFileSync(new URL("core/utils.js", kit), "utf8")).toContain("__sveltekit_");
  });
});
