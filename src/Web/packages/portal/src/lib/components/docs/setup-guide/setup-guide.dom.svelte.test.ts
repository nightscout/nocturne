import { flushSync, mount, unmount } from "svelte";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { afterNavigate, type AfterNavigate } from "$app/navigation";
import { page } from "$app/state";
import { guide } from "./guide.svelte.js";
import SetupGuide from "./SetupGuide.svelte";

let screen: ReturnType<typeof mount>;

function at(hash: string) {
  Object.assign(page, { url: new URL(hash, "https://docs.example.com/docs/setup-guide") });
  flushSync();
}
const heading = () => document.querySelector<HTMLElement>("[data-guide-heading]")!;
const title = () => heading().textContent!.trim();

beforeEach(() => {
  document.body.innerHTML = "";
  window.scrollTo = () => {};
  Element.prototype.animate = () => ({ cancel() {}, currentTime: 0 }) as unknown as Animation;
  at("");
  screen = mount(SetupGuide, { target: document.body });
  flushSync();
  guide.clear();
  flushSync();
});

afterEach(() => void unmount(screen));

it("opens the screen of the address, and the front page without a plan", () => {
  const front = title();
  at("#map");
  expect(title()).toBe(front);
  at("#glucose");
  expect(title()).toBe(guide.question("glucose").title);
});

it("leads from a question that does not apply any more to the plan", () => {
  guide.answer("glucose", ["dexcom-g7"]);
  at("#map");
  const plan = title();
  at("#pump");
  expect(title()).toBe(plan);
  guide.answer("insulin", ["pump"]);
  flushSync();
  expect(title()).toBe(guide.question("pump").title);
});

it("welcomes a person who comes back", () => {
  const front = title();
  guide.answer("glucose", ["dexcom-g7"]);
  flushSync();
  expect(title()).not.toBe(front);
});

it("has a page title for each screen, without the name of a person", () => {
  const front = document.title;
  expect(front).not.toBe("");
  guide.answer("who", ["caregiver"]);
  guide.call("Zebedee");
  guide.answer("glucose", ["dexcom-g7"]);
  guide.answer("hosting", ["hosted"]);
  const [step] = guide.plan.chapters[0].steps;
  const hashes = [`#step/${step.id}`, `#stuck/${step.id}`, "#print"];
  const titles = ["#glucose", "#insulin", "#map", ...hashes].map((hash) => {
    at(hash);
    return document.title;
  });
  expect(new Set([front, ...titles]).size).toBe(7);
  expect(titles[0]).toContain("What measures their glucose?");
  expect(titles.join(" ")).not.toContain("Zebedee");
  at("");
  expect(document.title).toBe(front);
});

it("moves the focus to the heading of each new screen, and not on the first visit", () => {
  const navigated = vi.mocked(afterNavigate).mock.lastCall![0];
  const go = (type: string) => navigated({ type } as AfterNavigate);
  at("#glucose");
  go("enter");
  expect(document.activeElement).not.toBe(heading());
  go("goto");
  expect(document.activeElement).toBe(heading());
});

it("follows another tab", () => {
  guide.answer("glucose", ["dexcom-g7"]);
  window.dispatchEvent(new StorageEvent("storage", { key: null, newValue: null }));
  expect(guide.begun).toBe(false);
});
