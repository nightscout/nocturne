import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { renderMarkupInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import UiPackageTexts from "#lib/test-fixtures/UiPackageTexts.svelte";

/**
 * The texts `@nocturne/ui` has of its own, in each component that shows one or gives it to a screen
 * reader. Seeding fails for a text the transform did not extract. bits-ui sets an English
 * `aria-label` on some parts over the one it is given, so those parts draw their own element; the
 * markup shows which label won.
 */
const GERMAN: Record<string, string> = {
  Pagination: "de-pagination",
  "Go to previous page": "de-previous-page",
  "Go to next page": "de-next-page",
  "Page {0}": "de-page {0}",
  "More pages": "de-more-pages",
  Breadcrumb: "de-breadcrumb",
  More: "de-more",
  Close: "de-close",
  Calendar: "de-calendar",
  Previous: "de-previous",
  Next: "de-next",
  "Select a month": "de-month",
  "Select a year": "de-year",
  "Command palette": "de-command-title",
  "Search for a command to run": "de-command-description",
  Suggestions: "de-suggestions",
  Main: "de-main",
  Notifications: "de-notifications",
  "Syncing...": "de-syncing",
  // Drawn only in the browser: the close button of a toast, and an open tooltip.
  "Close notification": "de-close-notification",
  "Select to sync data": "de-sync",
};

let restore: () => void;
let german: string;
let english: string;

beforeAll(async () => {
  restore = await seedCatalogue(Object.entries(GERMAN).map(([text, de]) => ({ text, de })));
  const view = { component: UiPackageTexts, viewProps: {} };
  german = await renderMarkupInLanguage("de", view);
  english = await renderMarkupInLanguage("en", view);
}, 120_000);

afterAll(() => restore?.());

/** The markup of one part of the fixture. */
function part(markup: string, name: string): string {
  const [, from] = markup.split(`data-part="${name}"`);
  expect(from, `the fixture has a part ${name}`).toBeDefined();
  return from.split("data-part=")[0];
}

describe("the texts of @nocturne/ui under the production translation transform", () => {
  it.each([
    ["pagination", 'aria-label="de-pagination"', 'aria-label="Pagination"'],
    ["pagination", 'aria-label="de-previous-page"', 'aria-label="Go to previous page"'],
    ["pagination", 'aria-label="de-next-page"', 'aria-label="Go to next page"'],
    ["pagination", 'aria-label="de-page 2"', 'aria-label="Page 2"'],
    ["pagination", "de-more-pages", "More pages"],
    ["pagination", ">de-previous<", ">Previous<"],
    ["pagination", ">de-next<", ">Next<"],
    ["breadcrumb", 'aria-label="de-breadcrumb"', 'aria-label="Breadcrumb"'],
    ["breadcrumb", ">de-more<", ">More<"],
    ["dialog", ">de-close<", ">Close<"],
    ["sheet", ">de-close<", ">Close<"],
    ["calendar", 'aria-label="de-calendar ', 'aria-label="Calendar '],
    ["calendar", 'aria-label="de-previous"', 'aria-label="Previous"'],
    ["calendar", 'aria-label="de-next"', 'aria-label="Next"'],
    ["range-calendar", 'aria-label="de-calendar ', 'aria-label="Calendar '],
    ["range-calendar", 'aria-label="de-previous"', 'aria-label="Previous"'],
    ["range-calendar", 'aria-label="de-next"', 'aria-label="Next"'],
    ["range-calendar", 'aria-label="de-month"', 'aria-label="Select a month"'],
    ["range-calendar", 'aria-label="de-year"', 'aria-label="Select a year"'],
    ["command", "de-command-title", "Command palette"],
    ["command", "de-command-description", "Search for a command to run"],
    ["command", 'aria-label="de-suggestions"', 'aria-label="Suggestions"'],
    ["navigation-menu", 'aria-label="de-main"', 'aria-label="Main"'],
    ["toaster", 'aria-label="de-notifications ', 'aria-label="Notifications '],
    ["glucose", "de-syncing", "Syncing..."],
  ])("shows the text of the %s in the language of the page: %s", (name, inGerman, inEnglish) => {
    expect(part(german, name)).toContain(inGerman);
    expect(part(german, name)).not.toContain(inEnglish);
    expect(part(english, name)).toContain(inEnglish);
  });
});
