/**
 * Plays every built film in a browser, without rendering it, and fails when one cannot show what
 * its script says: `node scripts/play.js [--features] [name...]`. It moves to the moment each beat
 * is on screen and reports a page error, a remote function the fixture lacks, a scene with nothing
 * to frame, an action with nothing to act on, and a beat whose target is not on the page.
 */
import { chromium } from "@playwright/test";
import { sampleTimes } from "../src/tour/timing.js";
import { kindOf } from "./kind.js";
import { serveComposition } from "./serve.js";

const kind = kindOf(process.argv.slice(2));
const names = kind.names.length
  ? kind.names
  : Object.keys(kind.list).filter((name) => kind.hasFilm(name));
const LIMIT = 120_000;

const browser = await chromium.launch();

async function play(name) {
  const film = await kind.loadFilm(name);
  const composition = await serveComposition(kind.composition(name));
  const page = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
  const problems = new Set();
  // A film that throws while it sets up never registers its timeline, so its error ends the wait.
  const broken = new Promise((resolve) =>
    page.on("pageerror", (error) => resolve(problems.add(error.message)))
  );
  page.on("console", (message) => {
    if (message.type() === "error" || /^\[(replay|tour)\]/.test(message.text()))
      problems.add(message.text());
  });
  try {
    // What a render has in place before the composition's own script: the timelines, and a `Date` that
    // returns its own instances to a class that extends it.
    await page.addInitScript(() => {
      window.__timelines = {};
      const Native = Date;
      window.Date = function (...args) {
        return new Native(...args);
      };
      Object.setPrototypeOf(window.Date, Native);
      window.Date.prototype = Native.prototype;
    });
    await page.goto(`${composition.url}/index.html`);
    const ready = page.waitForFunction(() => Boolean(window.__timelines.main), null, {
      timeout: LIMIT,
    });
    ready.catch(() => {});
    await Promise.race([ready, broken]);
    if (!(await page.evaluate(() => Boolean(window.__timelines.main)))) return [...problems];
    if (!(await page.evaluate(() => new Date() instanceof Date)))
      problems.add("a date is not a Date, so charts draw it as a number");
    for (const at of sampleTimes(film).flat()) {
      for (const note of await page.evaluate((t) => window.__timelines.main.data.lostAt(t), at)) {
        problems.add(`nothing to point at for "${note}"`);
      }
    }
  } catch (error) {
    problems.add(error.message);
  } finally {
    await page.close();
    composition.close();
  }
  return [...problems];
}

let failed = false;
const queue = [...names];
const work = async () => {
  for (let name = queue.shift(); name; name = queue.shift()) {
    const problems = await play(name);
    failed ||= problems.length > 0;
    console.log(problems.length ? `${name}: failed\n  ${problems.join("\n  ")}` : `${name}: plays`);
  }
};
await Promise.all([work(), work(), work()]);
await browser.close();
process.exit(failed ? 1 : 0);
