import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { HOME_ASSISTANT } from "@nocturne/app/constants/home-assistant";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, control, press, show, text } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import { endOf, readCopy, stepMark } from "./plan-copy.js";
import { product } from "./products.js";
import { stepText } from "./steps.svelte.js";
import StepScreen from "./StepScreen.svelte";
import type { Answers, QuestionId } from "./types.js";

const PLAN: Answers = {
  start: ["nocturne"],
  glucose: ["dexcom-g7"],
  insulin: ["none"],
  places: ["home"],
  displays: ["homeassistant"],
  people: ["nobody"],
  more: ["nothing"],
};
const ONE_STEP = "homeassistant/add-connector";
const IDS = product("homeassistant").steps.map((kind) => `homeassistant/${kind}`);
const STORED = "nocturne-docs:setup-guide";

const places = () =>
  guide.plan.chapters.flatMap((chapter) =>
    chapter.steps
      .map((step, index) => ({ chapter, step, index }))
      .filter(({ step }) => step.product === "homeassistant")
  );
const texts = () =>
  places().map(({ step, chapter }) => stepText(step, chapter.id, guide.stepReader));

beforeEach(() => {
  window.scrollTo = () => {};
  guide.clear();
  for (const [id, options] of Object.entries(PLAN)) guide.answer(id as QuestionId, options);
  guide.reachMap();
});
afterEach(close);

describe("Home Assistant in the guide", () => {
  it("has its own steps, each with its own sign, and sends nobody to the page in Nocturne", () => {
    expect(places().map(({ step }) => step.id)).toEqual(IDS);
    expect(new Set(texts().map(({ sees }) => sees)).size).toBe(IDS.length);
    expect(JSON.stringify(texts())).not.toContain("/settings/connectors");
  });

  it("has the Marketplace first and HACS for older versions, with the address to copy", () => {
    const [add] = texts();
    show(StepScreen, { place: places()[0], stuck: false });
    expect(document.querySelector("code")?.textContent).toBe(HOME_ASSISTANT.repository);
    const said = text();
    const version = said.indexOf(
      "To see the version, open Settings, and then About, in Home Assistant."
    );
    expect(version).toBeGreaterThan(-1);
    expect(version).toBeLessThan(said.indexOf(add.ways![0].title));
    expect(control("Copy")).toBeDefined();
    const [marketplace, hacs] = add.ways!;
    expect(marketplace.title).toBe(`Version ${HOME_ASSISTANT.marketplaceFrom} or later`);
    expect(marketplace.body.join(" ")).toMatch(
      /^This needs a GitHub account.*free account at github\.com.*warning.*accept it.*“Add from link”.*“GitHub link”/
    );
    expect(marketplace.body.join(" ")).not.toMatch(/custom repositor/i);
    expect(marketplace.action).toBeUndefined();
    expect(hacs.title).toBe(`Version ${HOME_ASSISTANT.hacsUntil} or older`);
    expect(hacs.body.join(" ")).toContain("“Custom repositories”");
    expect(control("Open hacs.xyz")?.getAttribute("href")).toBe("https://hacs.xyz");
    // The link is only for the exception, so it is not the main button.
    expect(control("Open hacs.xyz")!.className).not.toContain("bg-primary");
    expect(control("I see this")!.className).toContain("bg-primary");
    // Without this, the page asks for an address that no button here uses.
    expect(document.querySelector("#docs-site")).toBeNull();
  });

  it("has a restart only for HACS, or when a repair of Home Assistant says so", () => {
    const [marketplace, hacs] = texts()[1].ways!;
    expect(marketplace.body.join(" ")).toMatch(/“Install”.*“Install” again.*opens by itself/);
    expect(marketplace.body.join(" ")).not.toContain("restart");
    expect(hacs.body.join(" ")).toContain("Then restart Home Assistant.");
    const others = texts()
      .flatMap(({ body, fixes }) => [...body, ...fixes.map(({ fix }) => fix)])
      .filter((line) => /restart/i.test(line) && !line.startsWith("A restart can need"));
    expect(others.length).toBeGreaterThan(0);
    for (const line of others) expect(line).toContain("Repairs");
  });

  it("helps where a person can stop in the Marketplace, and shows no doubt about it", () => {
    const problems = texts().flatMap(({ fixes }) => fixes.map(({ problem }) => problem));
    expect(problems).toEqual(
      expect.arrayContaining([
        "Settings has no Marketplace",
        "The Marketplace wants a connection to GitHub",
        "It says that the repository is there already",
        "I closed the setup",
      ])
    );
    expect(JSON.stringify(texts())).not.toMatch(/confirm|possibly/i);
  });

  it("names the settings of the integration in its own words", () => {
    docsSite.set("zebedee.example.com");
    const connect = texts()[2];
    show(StepScreen, { place: places()[2], stuck: false });
    expect(text()).toContain("What Home Assistant asks, and what to answer");
    // To copy it, and as the answer.
    expect(text().split("https://zebedee.example.com")).toHaveLength(3);
    expect(connect.asked).toEqual([
      { asks: "Instance URL", answer: "https://zebedee.example.com" },
      {
        asks: "Glucose units",
        answer: "“Same as Nocturne”. You can also select “mg/dL” or “mmol/L”.",
      },
      { asks: "The page of Nocturne that opens", answer: "Sign in, and select “Approve”." },
    ]);
  });

  it("does not say that values start in one unit", () => {
    expect(JSON.stringify(texts())).not.toMatch(/(start|begin|first|always)[^.]*mg\/dL/i);
  });

  it("says before a change of the unit to look at the automations", () => {
    const help = texts()[3].fixes.filter(({ fix }) => /Glucose units|Same as Nocturne/.test(fix));
    expect(help).toHaveLength(2);
    for (const { fix } of help) expect(fix).toContain("Check the automations first");
  });
});

describe("a plan from before these steps", () => {
  function stored(done: string[]) {
    localStorage.setItem(
      STORED,
      JSON.stringify({
        answers: PLAN,
        open: [],
        name: "",
        done,
        aside: [],
        mapped: true,
        savedAt: Date.now(),
      })
    );
    guide.sync({ key: STORED, newValue: localStorage.getItem(STORED) });
  }

  it("keeps Home Assistant finished", () => {
    stored([ONE_STEP]);
    expect(places().every(({ step }) => guide.isDone(step))).toBe(true);
    expect(guide.done).not.toContain(ONE_STEP);
  });

  it("has nothing of it finished when it was not", () => {
    stored(["dexcom/add-connector"]);
    expect(places().some(({ step }) => guide.isDone(step))).toBe(false);
  });

  it("keeps it in a link that was made then", () => {
    const query = new URLSearchParams({ copy: "plan" });
    for (const [id, options] of Object.entries(PLAN)) query.set(id, options.join("."));
    query.set("done", stepMark(ONE_STEP));
    query.set("end", endOf(query));
    expect(readCopy(`#${query}`)?.done).toEqual(IDS);
    query.delete("done");
    query.set("end", endOf(query));
    expect(readCopy(`#${query}`)?.done).toEqual([]);
  });
});

it("copies the address of the repository, and not of the site", async () => {
  docsSite.set("zebedee.example.com");
  const copied: string[] = [];
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText: async (what: string) => void copied.push(what) },
  });
  show(StepScreen, { place: places()[0], stuck: false });
  await press("Copy");
  expect(copied).toEqual([HOME_ASSISTANT.repository]);
});
