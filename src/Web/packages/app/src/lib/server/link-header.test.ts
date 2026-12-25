import { describe, expect, it } from "vitest";
import { earlyHintsLink } from "./link-header";

const PAGE = new URL("https://dev.example.test/reports/agp");
const page = (...tags: string[]) => `<html><head>${tags.join("\n")}</head><body></body></html>`;

const CSS = '<link href="../_app/immutable/assets/0.A.css" rel="stylesheet">';
const FONT =
  '<link rel="preload" as="font" type="font/woff2" crossorigin href="../_app/immutable/assets/f.A.woff2">';

describe("earlyHintsLink", () => {
  it("names the stylesheets and fonts by their path on the host", () => {
    expect(earlyHintsLink(page(CSS, FONT), PAGE)).toBe(
      '</_app/immutable/assets/0.A.css>; rel="preload"; as="style", ' +
        '</_app/immutable/assets/f.A.woff2>; rel="preload"; as="font"; type="font/woff2"; crossorigin'
    );
  });

  it("leaves out modulepreloads, icons and a stylesheet that is already inline", () => {
    const html = page(
      '<link rel="modulepreload" href="../_app/immutable/entry/start.A.js">',
      '<link rel="icon" href="../logos/nocturne.png" />',
      '<link href="../_app/immutable/assets/1.A.css" rel="stylesheet" disabled media="(max-width: 0)">'
    );
    expect(earlyHintsLink(html, PAGE)).toBe("");
  });

  it("reads only the head", () => {
    expect(earlyHintsLink(`<head></head><body>${CSS}</body>`, PAGE)).toBe("");
    expect(earlyHintsLink(`<div>${CSS}</div>`, PAGE)).toBe("");
  });
});
