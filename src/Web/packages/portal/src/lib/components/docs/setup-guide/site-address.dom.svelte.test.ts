import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import QRCode from "qrcode";
import { flushSync } from "svelte";
import { goto } from "$app/navigation";
import { page } from "$app/state";
import { trackPageview } from "#lib/analytics.js";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, press, show, text, type } from "#lib/test-stubs/guide-screen.js";
import DeviceScreen from "./DeviceScreen.svelte";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import { copyFragment } from "./plan-copy.js";
import { linkedPlan } from "./plan-link.js";
import { questionText } from "./question-text.svelte.js";
import SetupGuide from "./SetupGuide.svelte";
import { stepText, type StepReader } from "./steps.svelte.js";
import StepScreen from "./StepScreen.svelte";
import { titleOf } from "./titles.svelte.js";
import type { Answers, QuestionId } from "./types.js";
import ViewersScreen from "./ViewersScreen.svelte";

const HOST = "zebedee.nocturne.run";
const SITE = `https://${HOST}`;
const PLAN: Answers = {
  who: ["self"],
  start: ["nightscout"],
  glucose: ["dexcom-g7"],
  insulin: ["pump"],
  pump: ["omnipod-5"],
  runner: ["loop"],
  places: ["phone", "home", "bed"],
  displays: ["sugarmate", "homeassistant", "phone-browser", "clock"],
  people: ["family"],
  more: ["nothing"],
  hosting: ["self-hosted"],
  server: ["linux"],
  chat: ["discord", "telegram"],
};
/** Words for the address that a screen may use only while the guide does not know it. */
const UNKNOWN = /the address of (your|the)( own)?( Nocturne)? site(?! is copied)/i;

const places = () =>
  guide.plan.chapters.flatMap((chapter) =>
    chapter.steps.map((step, index) => ({ chapter, step, index }))
  );
const placeOf = (kind: string, product?: string) =>
  places().find(({ step }) => step.kind === kind && (!product || step.product === product))!;
const copyLine = () =>
  [...document.querySelectorAll("code")].map((code) => code.textContent).filter(Boolean);
/** All that a step says, without the label of the block with the address. */
const said = (reader: StepReader) =>
  places().map(({ chapter, step }) => ({ id: step.id, ...stepText(step, chapter.id, reader) }));

beforeEach(() => {
  window.scrollTo = () => {};
  guide.clear();
  guide.printing = false;
  Object.assign(page, { url: new URL("https://docs.example.com/docs/setup-guide") });
  vi.mocked(goto).mockClear();
  for (const [id, options] of Object.entries(PLAN)) guide.answer(id as QuestionId, options);
  guide.reachMap();
});
afterEach(() => {
  close();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  delete window.plausible;
});

describe("the address of the site", () => {
  it("is in the first sentence of a step that enters it in an app, with a button to copy it", async () => {
    docsSite.set(HOST);
    const copied: string[] = [];
    vi.stubGlobal("navigator", {
      clipboard: { writeText: async (what: string) => void copied.push(what) },
    });
    for (const id of ["sugarmate", "loop"]) {
      const place = placeOf("enter-site-in-app", id);
      expect(stepText(place.step, place.chapter.id, guide.stepReader).body[0]).toMatch(
        new RegExp(`^Enter ${SITE} and `)
      );
      show(StepScreen, { place, stuck: false });
      expect(copyLine()).toEqual([SITE]);
      expect(document.querySelector("#docs-site")).toBeNull();
      await press("Copy");
    }
    expect(copied).toEqual([SITE, SITE]);
  });

  it("has no other words in any step while the guide knows it", () => {
    docsSite.set(HOST);
    expect(guide.stepReader.site).toBe(SITE);
    const wrong = said(guide.stepReader).filter((step) => UNKNOWN.test(JSON.stringify(step)));
    expect(wrong.map(({ id }) => id)).toEqual([]);
    show(ViewersScreen, {
      chapter: placeOf("enter-site-in-app", "loop").chapter,
      onmoved: () => {},
      onleave: () => {},
    });
    expect(text()).toContain(`enter ${SITE}.`);
  });

  it("is asked for in each step that uses it, one time, and is there after the answer", async () => {
    const asking = places().filter(
      ({ chapter, step }) => stepText(step, chapter.id, guide.stepReader).site
    );
    expect(asking.map(({ step }) => step.kind)).toEqual(
      expect.arrayContaining(["open-site", "enter-site-in-app", "connect-home-assistant"])
    );
    for (const place of asking) {
      docsSite.clear();
      show(StepScreen, { place, stuck: false });
      expect(document.querySelectorAll("#docs-site"), place.step.id).toHaveLength(1);
      expect(copyLine(), place.step.id).toEqual([]);
      await type("#docs-site", HOST);
      expect(copyLine(), place.step.id).toEqual([SITE]);
      expect(document.querySelectorAll("#docs-site"), place.step.id).toHaveLength(1);
    }
  });

  it.each([
    HOST,
    `${SITE}/`,
    `http://${HOST}`,
    `  HTTPS://Zebedee.Nocturne.run/reports/agp?days=7#top `,
    `${HOST}.`,
  ])("is the same for %j", async (typed) => {
    show(StepScreen, { place: placeOf("enter-site-in-app", "sugarmate"), stuck: false });
    await type("#docs-site", typed);
    expect(copyLine()).toEqual([SITE]);
  });

  it.each([
    "zebedee",
    "javascript:alert(1)",
    "<img src=x>.example.com",
    "sam@example.com:pw",
    `http://${HOST}:8080`,
    "192.168.1.5",
  ])("is not shown for %j, which is no address of a site", async (typed) => {
    show(StepScreen, { place: placeOf("enter-site-in-app", "sugarmate"), stuck: false });
    await type("#docs-site", typed);
    expect(copyLine()).toEqual([]);
    expect(guide.stepReader.site).toBeUndefined();
    expect(text()).toContain("Enter the address of your Nocturne site and the token");
  });

  it("keeps its port, in the address and in the links to the site", async () => {
    show(StepScreen, { place: placeOf("open-site"), stuck: false });
    await type("#docs-site", `${SITE}:8443/`);
    expect(copyLine()).toEqual([`${SITE}:8443`]);
    close();
    show(StepScreen, { place: placeOf("create-read-token", "sugarmate"), stuck: false });
    expect(document.querySelector("a[href*='create-token']")!.getAttribute("href")).toBe(
      `${SITE}:8443/settings/connectors?create-token=sugarmate`
    );
  });

  it("has help for a second site on an own server, wherever the help shows the address", () => {
    const MORE =
      "If your own server has more than one site, put the name of your site before the domain, for example https://myfamily.example.com.";
    docsSite.set(HOST);
    const { chapter } = placeOf("enter-site-in-app", "loop");
    const using = () =>
      places().filter(
        ({ chapter: part, step }) => stepText(step, part.id, guide.stepReader).site === true
      );
    for (const hosting of ["self-hosted", "hosted"]) {
      guide.answer("hosting", [hosting]);
      const own = hosting === "self-hosted";
      expect(using().length).toBeGreaterThan(3);
      for (const place of using()) {
        if (place.step.kind === "check-nobody-uses-nightscout") continue;
        show(StepScreen, { place, stuck: true });
        expect(text().includes(MORE), `${hosting} ${place.step.id}`).toBe(own);
        show(StepScreen, { place, stuck: false });
        expect(text()).not.toContain(MORE);
      }
      show(ViewersScreen, { chapter, onmoved: () => {}, onleave: () => {} });
      expect(text().includes(MORE), hosting).toBe(own);
    }
  });

  it("can be corrected on each screen that shows it, also when it was half typed", async () => {
    const help = placeOf("connect-home-assistant");
    const { chapter } = placeOf("enter-site-in-app", "loop");
    const screens = [
      () => show(StepScreen, { place: help, stuck: false }),
      () => show(StepScreen, { place: help, stuck: true }),
      () => show(ViewersScreen, { chapter, onmoved: () => {}, onleave: () => {} }),
    ];
    for (const screen of screens) {
      docsSite.set("zebedee.no");
      screen();
      expect(copyLine()).toContain("https://zebedee.no");
      expect(document.querySelector("#docs-site")).toBeNull();
      await press("Change the address");
      expect(document.activeElement?.id).toBe("docs-site");
      await type("#docs-site", HOST);
      expect(copyLine()).toContain(SITE);
      expect(document.querySelectorAll("#docs-site")).toHaveLength(1);
    }
  });

  it("gives the bot the name that a provider put into it, and not the domain of an own server", () => {
    docsSite.set(HOST);
    const link = () =>
      JSON.stringify(said(guide.stepReader).find(({ id }) => id.endsWith("/link-chat-account")));

    expect(link()).toContain("enter the slug that you selected in the setup of your site.");
    expect(link()).not.toContain("zebedee");

    guide.answer("hosting", ["hosted"]);
    expect(link()).toContain("enter zebedee.");
    expect(link()).toContain("/connect zebedee");
  });
});

describe("the address stays in this browser", () => {
  beforeEach(() => docsSite.set(HOST));

  it("and is not in the link of the plan", () => {
    guide.finish(places()[0].step);
    expect(decodeURIComponent(copyFragment(guide))).not.toMatch(/zebedee|nocturne\.run/i);
    expect(decodeURIComponent(linkedPlan(guide.products))).not.toMatch(/zebedee|nocturne\.run/i);
  });

  it("and is not in the code of the plan", async () => {
    const drawn: string[] = [];
    vi.spyOn(QRCode, "toDataURL").mockImplementation(async (content: unknown) => {
      drawn.push(String(content));
      return "data:,";
    });
    show(DeviceScreen, {});
    await vi.waitFor(() => expect(drawn).toHaveLength(1));
    expect(decodeURIComponent(drawn[0])).not.toMatch(/zebedee|nocturne\.run/i);
  });

  it("and is not in an event for the count, also after the person copies it", async () => {
    vi.stubGlobal("navigator", { clipboard: { writeText: async () => {} } });
    const plausible = vi.fn();
    window.plausible = plausible;
    for (const place of places()) {
      show(StepScreen, { place, stuck: true });
      show(StepScreen, { place, stuck: false });
      if (copyLine().includes(SITE)) await press("Copy");
      guide.finish(place.step);
    }
    trackPageview(undefined, new URL("https://docs.example.com/docs/setup-guide#map"));
    await vi.waitFor(() => expect(plausible.mock.calls.length).toBeGreaterThan(3));
    expect(JSON.stringify(plausible.mock.calls)).not.toMatch(/zebedee|nocturne\.run/i);
  });

  it("and is not in a title, which goes to the history, or in the question for other people", () => {
    for (const { chapter, step } of places()) {
      const seen = [
        titleOf({ kind: "step", id: step.id, stuck: false }, guide),
        titleOf({ kind: "step", id: step.id, stuck: true }, guide),
        questionText(guide, chapter, step, []),
      ];
      expect(seen.join(" "), step.id).not.toMatch(/zebedee|nocturne\.run/i);
    }
  });

  it("and is not on a step that the browser prints", async () => {
    // What stays on paper: the classes of Tailwind have no effect here.
    const paper = () => {
      const copy = document.body.cloneNode(true) as HTMLElement;
      for (const hidden of copy.querySelectorAll('[class*="print:hidden"]')) hidden.remove();
      return copy.textContent;
    };
    const { chapter } = placeOf("enter-site-in-app", "loop");
    show(SetupGuide, {});
    window.dispatchEvent(new Event("beforeprint"));
    expect(guide.printing).toBe(true);
    for (const place of places()) {
      for (const stuck of [false, true]) {
        show(StepScreen, { place, stuck });
        for (const button of document.querySelectorAll<HTMLElement>("[aria-controls$='-code']")) {
          button.click();
          flushSync();
          expect(document.body.textContent).toContain(`${SITE}/`);
        }
        expect(paper(), place.step.id).not.toContain(HOST);
      }
    }
    show(ViewersScreen, { chapter, onmoved: () => {}, onleave: () => {} });
    expect(paper()).not.toContain(HOST);

    show(SetupGuide, {});
    window.dispatchEvent(new Event("afterprint"));
    expect(guide.stepReader.site).toBe(SITE);
  });

  it("and is on paper only when the person selects that", async () => {
    show(OnePage, {});
    expect(text()).not.toContain(HOST);
    document.querySelector<HTMLElement>("#print-site")!.click();
    await vi.waitFor(() => expect(text()).toContain(SITE));
    docsSite.clear();
    show(OnePage, {});
    expect(document.querySelector("#print-site")).toBeNull();
  });
});
