import assert from "node:assert/strict";
import { after, afterEach, before, beforeEach, test } from "node:test";
import { chromium, type Browser, type Page } from "@playwright/test";
import { unsettled } from "./unsettled.js";

const SVG = "<svg viewBox='0 0 9 9' xmlns='http://www.w3.org/2000/svg'><circle r='9' /></svg>";
const PICTURE = `data:image/svg+xml,${encodeURIComponent(SVG)}`;

let browser: Browser;
let page: Page;

before(async () => {
  browser = await chromium.launch();
});
after(() => browser.close());

beforeEach(async () => {
  page = await browser.newPage();
});
afterEach(() => page.close());

/**
 * An artwork of water-ui as a server-rendered page has it: the stills of both surfaces, then the
 * canvas.
 */
async function show(stills: string): Promise<void> {
  await page.setContent(
    `<html data-hydrated>
      <style>
        .nwc-frame { position: relative; width: 64px; height: 64px; overflow: hidden }
        .nwc-still, canvas { position: absolute; inset: 0 }
        .nwc-still--dark { display: none }
      </style>
      <div class="nwc-frame">${stills}<canvas width="64" height="64"></canvas></div>
    </html>`,
    { waitUntil: "domcontentloaded" }
  );
}

const still = (surface: string, inner: string) =>
  `<span class="nwc-still nwc-still--${surface}">${inner}</span>`;
const reasons = () => page.evaluate(unsettled, false);

test("an artwork is not painted while its canvas is blank and nothing is under it", async () => {
  await show("");
  assert.deepEqual(await reasons(), ["1 artwork not painted"]);

  await page.evaluate(() =>
    document.querySelector("canvas")!.getContext("2d")!.fillRect(9, 9, 9, 9)
  );
  assert.deepEqual(await reasons(), []);
});

test("an artwork is painted by the still under its canvas, which stays blank", async () => {
  await show(still("light", `<img src="${PICTURE}">`) + still("dark", '<img loading="lazy">'));
  await page.waitForFunction(() => document.querySelector("img")!.naturalWidth > 0);
  assert.deepEqual(await reasons(), []);
});

test("an artwork is not painted while the image of its still loads", async () => {
  await page.route("**/still.webp", () => {});
  await show(still("light", '<img src="http://localhost/still.webp">'));
  assert.deepEqual(await reasons(), ["1 artwork not painted"]);
});

test("an artwork is not painted by a still whose image failed", async () => {
  await page.route("**/still.webp", (route) => route.abort());
  await show(still("light", '<img src="http://localhost/still.webp">'));
  await page.waitForFunction(() => document.querySelector("img")!.complete);
  assert.deepEqual(await reasons(), ["1 artwork not painted"]);
});

test("an artwork is not painted by the still of the other theme", async () => {
  await show(still("dark", `<img src="${PICTURE}">`));
  assert.deepEqual(await reasons(), ["1 artwork not painted"]);
});

test("an artwork is painted by the plain icon of a still without an image", async () => {
  await show(still("light", SVG));
  assert.deepEqual(await reasons(), []);
});
