import { flushSync, mount, unmount } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { afterNavigate, goto, type AfterNavigate } from "$app/navigation";
import { page } from "$app/state";
import { guide } from "./guide.svelte.js";
import { copyFragment, readCopy } from "./plan-copy.js";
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

describe("a step that the guide does not have any more", () => {
  const ids = () => guide.plan.chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
  const ownerOf = (id: string) => id.split("/")[0];
  /** Follows the address that the guide puts in place of the old one. */
  const follow = (hash: string) => {
    vi.mocked(goto).mockClear();
    at(hash);
    const [[address, options] = []] = vi.mocked(goto).mock.calls;
    if (address) at(String(address).replace(/^[^#]*/, ""));
    return { address: String(address), options };
  };

  beforeEach(() => {
    guide.answer("glucose", ["dexcom-g7"]);
    guide.answer("insulin", ["none"]);
    guide.answer("hosting", ["self-hosted"]);
    guide.answer("places", ["clock"]);
    flushSync();
  });

  it("opens what is left of the same thing, and Back does not come to it again", () => {
    const cut = ids()
      .map(ownerOf)
      .find((owner, index, all) => all.indexOf(owner) !== index)!;
    const own = ids().filter((id) => ownerOf(id) === cut);
    expect(own.length).toBeGreaterThan(1);
    const first = follow(`#step/${cut}/gone`);
    expect(first.address.endsWith(`#step/${own[0]}`)).toBe(true);
    expect(first.options).toMatchObject({ replaceState: true });
    guide.finish(guide.find(own[0])!.step);
    expect(follow(`#stuck/${cut}/gone`).address.endsWith(`#step/${own[1]}`)).toBe(true);
  });

  it("opens the next step when nothing is left of it", () => {
    const next = guide.nextStep(guide.next!)!;
    expect(follow("#step/gone/gone").address.endsWith(`#step/${next.id}`)).toBe(true);
  });

  it("loses nothing else of a saved plan", () => {
    const [kept] = guide.next!.steps;
    guide.call("Robin");
    guide.finish(kept);
    guide.setAside(guide.plan.chapters.at(-1)!);
    const stored = Object.entries(localStorage).find(([, value]) => value.includes(kept.id))!;
    const saved = JSON.parse(stored[1]);
    saved.done.unshift("gone/gone");
    guide.sync({ key: stored[0], newValue: JSON.stringify(saved) });
    flushSync();
    expect(guide.answers).toEqual(saved.answers);
    expect(guide.name).toBe("Robin");
    expect(guide.aside).toEqual(saved.aside);
    expect(guide.isDone(kept)).toBe(true);
    expect(readCopy(copyFragment(guide))?.done).toEqual([kept.id]);
  });
});
