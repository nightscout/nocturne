import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { readFileSync } from "node:fs";
import { CONNECTOR_SOURCES } from "@nocturne/api-client/data-sources";
import { goto } from "$app/navigation";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, control, opened, press, show, text, type } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import { readCopy } from "./plan-copy.js";
import PlanMap from "./PlanMap.svelte";
import { MORE_SOURCES, product, type ProductId } from "./products.js";
import QuestionScreen from "./QuestionScreen.svelte";
import StepScreen from "./StepScreen.svelte";
import { syncSwitches } from "./steps.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const ANSWERS: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  phone: ["iphone"],
  app: ["maker-app"],
  insulin: ["none"],
  places: ["bed"],
  displays: ["clock"],
  people: ["nobody"],
  hosting: ["hosted"],
};
const answer = (more: Answers = {}) => {
  for (const [id, options] of Object.entries({ ...ANSWERS, ...more })) {
    guide.answer(id as QuestionId, options);
  }
};
const ask = () => show(QuestionScreen, { id: "more" as QuestionId });
const steps = () => guide.plan.chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
const showStep = (id: string) => show(StepScreen, { place: guide.find(id)!, stuck: false });
const finishAll = () => {
  for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
};

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});
afterEach(close);

describe("the question about what else a person uses", () => {
  it("comes near the end, and is easy to leave without an answer", async () => {
    answer();
    const before = steps();
    expect(guide.after("people")).toBe("more");
    expect(guide.after("more")).toBe("hosting");
    for (const leave of ["Skip", "Nothing else"]) {
      ask();
      await press(leave);
      if (leave !== "Skip") await press("Continue");
      expect(opened().at(-1)).toBe("hosting");
      expect(steps()).toEqual(before);
    }
  });

  it("has Nothing else first, which clears the others", async () => {
    answer({ phone: ["android"] });
    ask();
    const names = [...document.querySelectorAll("label")].map((card) => card.textContent!.trim());
    expect(names[0]).toMatch(/^Nothing else/);
    expect(names).toHaveLength(MORE_SOURCES.length + 1);
    await press("Oura");
    await press("Tidepool");
    expect(guide.answers.more).toEqual(["oura", "tidepool"]);
    await press("Nothing else");
    expect(guide.answers.more).toEqual(["nothing"]);
    await press("Gluroo");
    expect(guide.answers.more).toEqual(["gluroo"]);
  });

  it("leads a person who searches for mylife to Glooko, here and elsewhere", async () => {
    answer();
    for (const id of ["more", "glucose"] satisfies QuestionId[]) {
      show(QuestionScreen, { id });
      if (!document.querySelector("input[type=search]")) await press("Search");
      await type("input[type=search]", "mylife");
      expect(document.querySelector("[data-no-answer]")!.textContent).toContain("Glooko");
      expect(text()).not.toMatch(/20\d\d/);
    }
  });

  it("finds the app for another phone, and does not let a person select it", async () => {
    answer();
    ask();
    expect(text()).toContain("This list has no Android apps.");
    await type("input[type=search]", "uploader");
    expect(document.querySelectorAll("label")).toHaveLength(0);
    expect(text()).toContain("Nightscout Uploader is only for an Android phone.");
  });

  it("asks a person with a site who runs it, only for what a server must have", async () => {
    answer({ start: ["nocturne"], more: ["oura"] });
    expect(guide.questions).not.toContain("hosting");
    guide.answer("more", ["googlehealth"]);
    expect(guide.questions).toContain("hosting");
    guide.reachMap();
    guide.answer("hosting", []);
    show(QuestionScreen, { id: "hosting" as QuestionId });
    expect(text()).toContain("Google Health works only if");
    expect(text()).not.toContain("bot");
    expect(text()).not.toContain("Set up alerts");
    await press("It runs on my own server");
    await press("Save this answer");
    expect(opened().at(-1)).toBe("map");
    expect(steps()).toContain("googlehealth/set-up-on-server");
  });
});

describe("a finished plan from before the question", () => {
  it("stays complete, with the question open", () => {
    answer();
    guide.reachMap();
    finishAll();
    const { answers } = guide;
    const done = [...guide.done];
    guide.adopt({ answers, open: [], done, aside: [], mapped: true });
    expect(guide.open).toEqual(["more"]);
    expect(guide.complete).toBe(true);
    expect(guide.done).toEqual(done);
    // Another changed answer does not lead to it.
    expect(guide.after("places")).toBeNull();
  });

  it("opens from a link of then, with every finished step", () => {
    // Made with the guide of commit 3f860e5173: Dexcom G7 and t:slim X2, all done.
    const old =
      "#copy=plan&who=self&start=new&glucose=dexcom-g7&phone=iphone&app=maker-app&insulin=pump&pump=tslim-x2&runner=Control-IQ&places=bed&displays=clock&people=family&hosting=hosted&done=a0u2y8.09sbg4.c6itzc.32sne9.hiwedz.93tucd.6zqes5.7ofxp3.ee8hu0.el0bji.fwcdir.503k2e.5ql5mx.ek9nyd&end=3kx3f9";
    guide.adopt(readCopy(old)!);
    expect(guide.done).toHaveLength(14);
    expect(guide.open).toEqual(["more"]);
    expect(guide.complete).toBe(true);
    const before = [...guide.done];
    guide.answer("more", ["myfitnesspal"]);
    expect(guide.done).toEqual(before);
    expect(guide.next?.id).toBe("more-data");
  });
});

describe("the steps", () => {
  const body = () => document.querySelector("main, body")!.textContent!.replace(/\s+/g, " ");

  it("say what to turn off, and where that data comes from", () => {
    answer({ insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"] });
    guide.answer("more", ["nocturneremote", "gluroo"]);
    showStep("gluroo/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("leave only “Sync manual BG” and “Sync notes” on. Turn off all the");
    expect(body()).toContain("Dexcom and Tandem Source");
    expect(body()).toContain("so leave it off here.");
    expect(body()).not.toContain("does not send therapy settings");
    showStep("nocturneremote/enter-account/glucose+insulin+carbs");
    expect(body()).toContain(
      "leave only “Sync manual BG”, “Sync notes”, “Sync activity”, “Sync food”, “Sync heart rate”, and “Sync sleep” on."
    );
    expect(body()).toContain("a dose or a meal can count two times");
    expect(body()).toContain("“Sync device status” has the status of the pump.");
    guide.answer("more", ["tidepool"]);
    showStep("tidepool/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("leave only “Sync manual BG” on.");
    expect(body()).not.toContain("therapy settings");
  });

  it("have the therapy settings of the account that brings the insulin", () => {
    answer({ more: ["gluroo", "nocturneremote"] });
    showStep("gluroo/enter-account/glucose");
    expect(body()).toContain("all the other “Sync” switches are on");
    expect(body()).toContain("Then turn “Sync profiles” off too.");
    showStep("nocturneremote/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("must come from one place");
    expect(body()).not.toContain("Then turn “Sync profiles” off too.");
    // Tidepool has the doses, and no therapy settings.
    guide.answer("more", ["tidepool", "gluroo"]);
    showStep("gluroo/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("Tidepool does not send therapy settings, so enter them in Nocturne.");
  });

  it("give no reason about doses for the readings, and say when to turn a switch on again", () => {
    answer({ more: ["gluroo"] });
    showStep("gluroo/enter-account/glucose");
    expect(body()).toContain("turn off “Sync glucose”. This data comes from Dexcom.");
    expect(body()).toContain("all the other “Sync” switches are on");
    expect(body()).not.toContain("count two times");
    expect(body()).not.toContain("turn on “");
    guide.answer("start", ["nightscout"]);
    showStep("gluroo/enter-account/glucose+insulin-nightscout+carbs-nightscout");
    expect(body()).toContain("what to turn on again");
    expect(body()).toContain(
      "is off already, turn off only “Sync glucose”, and leave all the others on."
    );
    showStep("nightscout/turn-off-nightscout-connector");
    expect(body()).toContain(
      "open Gluroo in Nocturne. Turn on all the switches that start with “Sync”, but leave “Sync glucose” off."
    );
    expect(body()).toContain("look at the therapy settings in Nocturne");
    show(OnePage, {});
    expect(text()).toContain("but leave “Sync glucose” off.");
    expect(text()).toContain("look at the therapy settings in Nocturne");
    // Nothing else has the glucose, and the second account leaves off what the first one has.
    guide.answer("glucose", ["dexcom-one-plus"]);
    guide.answer("more", ["gluroo", "nocturneremote"]);
    showStep("gluroo/enter-account/glucose-nightscout+insulin-nightscout+carbs-nightscout");
    expect(body()).toContain("is off already, leave all the switches that start with “Sync” on.");
    showStep("nocturneremote/enter-account/glucose+insulin+carbs");
    expect(body()).not.toContain("is off already");
    guide.answer("glucose", ["dexcom-g7"]);
    guide.answer("more", ["tidepool"]);
    showStep("nightscout/turn-off-nightscout-connector");
    expect(body()).toContain("Tidepool does not send therapy settings. When they change");
  });

  it("have the same warning on paper", () => {
    answer({ insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"] });
    guide.answer("more", ["gluroo", "googlehealth"]);
    show(OnePage, {});
    expect(text()).toContain("leave only “Sync manual BG” and “Sync notes” on.");
    expect(text()).toContain("“Sync profiles” has the therapy settings.");
    expect(text()).toContain("leave “Count meals as carbs” off");
  });

  it("name on paper what waits for an answer, and the question", () => {
    answer({ insulin: ["pump"], pump: [], more: ["gluroo", "tidepool", "oura"] });
    const waits = () =>
      [...document.querySelectorAll("[data-waits]")].map((line) =>
        line.textContent!.replace(/\s+/g, " ").trim()
      );
    show(OnePage, {});
    expect(waits()).toContainEqual(
      expect.stringMatching(
        /^Tidepool and Gluroo need an answer first\. Open the guide and answer: “/
      )
    );
    expect(waits()).toContainEqual(expect.stringMatching(/^It needs an answer first\. .*pump/));
    const parts = [...document.querySelectorAll("h2")].map((part) => part.textContent!.trim());
    const at = (name: string) => parts.findIndex((part) => part.startsWith(name));
    expect(at("Add the insulin")).toBe(at("Add more data") - 1);
    expect(text()).toContain("Oura: Nocturne does not get new data");
    guide.answer("more", ["gluroo"]);
    guide.answer("pump", ["tslim-x2"]);
    show(OnePage, {});
    expect(waits()).toContainEqual(expect.stringMatching(/^Gluroo needs an answer first\./));
    // The part of the pump has no steps yet.
    expect(waits()).toContainEqual(expect.stringMatching(/^It needs an answer first\./));
    guide.answer("runner", ["Control-IQ"]);
    show(OnePage, {});
    expect(waits()).toEqual([]);
  });

  it("do not say on paper that glucose shows while the plan asks for its way", () => {
    answer();
    show(OnePage, {});
    expect(text()).toContain("You can stop here");
    // Tandem Source has the glucose hours late, so the plan asks for the sensor.
    answer({ insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"], glucose: [] });
    show(OnePage, {});
    expect(text()).toContain("See the first reading");
    expect(text()).not.toContain("You can stop here");
  });

  it("name on paper each part that has no way yet", () => {
    answer({
      phone: ["android"],
      glucose: ["dexcom-one-plus"],
      insulin: ["pump"],
      pump: ["equil"],
      runner: ["by-hand"],
      more: ["nightscout-uploader"],
    });
    show(OnePage, {});
    const waits = () =>
      [...document.querySelectorAll("[data-waits]")].map((line) =>
        line.textContent!.replace(/\s+/g, " ").trim()
      );
    expect(waits()).toEqual([
      "It waits for a way to get this glucose into Nocturne.",
      "Nocturne may not get this data, so do not expect it in Nocturne.",
    ]);
    // Nightscout Uploader can send the glucose, so the person needs no other app.
    const doubt = document.querySelector("[data-unreadable]")!.textContent!;
    expect(doubt).toContain("If no other app or account sends");
    expect(doubt).not.toContain("Select an app");
    // Nightscout has this data now.
    guide.answer("start", ["nightscout"]);
    show(OnePage, {});
    expect(waits()).toContain(
      "Nocturne gets this data only through Nightscout for now, so keep Nightscout on."
    );
    // The app shows data and brings none.
    answer({ places: ["computer"], displays: ["windows-tray"] });
    show(OnePage, {});
    expect(waits()).toEqual([
      "Nocturne has no way for the Windows tray app yet. The other parts work without it.",
    ]);
    guide.answer("displays", ["windows-tray", "browser"]);
    show(OnePage, {});
    expect(waits()).toHaveLength(1);
  });

  it("are open again after each change of the switches", () => {
    answer({ more: ["gluroo"] });
    const isDone = () => guide.isDone(guide.find(now())!.step);
    const now = () => steps().find((id) => id.startsWith("gluroo/enter-account"))!;
    const finish = () => guide.finish(guide.find(now())!.step);
    finish();
    expect(isDone()).toBe(true);
    guide.answer("more", ["gluroo", "tidepool"]);
    expect(isDone()).toBe(false);
    finish();
    guide.answer("more", ["gluroo"]);
    expect(isDone()).toBe(false);
  });

  it("say nothing of the kind when nothing else brings the data", () => {
    answer({ glucose: [], more: ["gluroo"] });
    showStep("gluroo/enter-account");
    expect(body()).not.toContain("turn off");
    expect(body()).toContain("Make sure that all the switches that start with “Sync” are on.");
  });

  it("say the name that Nocturne gives to the readings of Nightscout Uploader", () => {
    answer({ phone: ["android"], glucose: ["meter"], app: [], more: ["nightscout-uploader"] });
    showStep("nightscout-uploader/enter-site-in-app");
    expect(body()).toContain("For example: https://KEY@home.example.com/api/v1");
    expect(body()).toContain("your Nocturne site in the place of home.example.com");
    expect(control("Copy")).toBeUndefined();
    docsSite.set("glucose.example.org");
    flushSync();
    expect(body()).toContain("https://KEY@glucose.example.org/api/v1");
    expect(body()).not.toContain("home.example.com");
    expect(control("Copy")).toBeDefined();
    // Paper has no address of a person unless they want it.
    show(OnePage, {});
    expect(text()).toContain("your Nocturne site in the place of home.example.com");
    expect(text()).not.toContain("glucose.example.org");
    showStep("nightscout-uploader/check-active");
    expect(body()).toContain("The word Active beside Dexcom.");
  });

  it("have no button to the person's own site for the token of another one", () => {
    answer({ more: ["nocturneremote"] });
    showStep("nocturneremote/create-read-token");
    expect(body()).toContain("All health data");
    expect(document.querySelector("a[href*='settings/connectors']")).toBeNull();
  });
});

describe("the switches of an account", () => {
  /** The labels of Nocturne, which are in a file that only the app can import. */
  const labels = new Map(
    [
      ...readFileSync("../app/src/lib/config/connector-property-labels.svelte.ts", "utf8").matchAll(
        /^ {4}Sync(\w+): \{\s+label: "([^"]+)"/gm
      ),
    ].map(([, type, label]) => [type, label])
  );
  const connectors = CONNECTOR_SOURCES.filter(({ id }) => MORE_SOURCES.some((more) => more === id));
  const accounts = connectors.filter(({ id }) => product(id).role === "account");

  /** No page has a switch for them. */
  const NO_SWITCH = ["PatientInsulins", "PatientDevices"];

  it("are all kept on or turned off on purpose", () => {
    expect(accounts.length).toBeGreaterThan(2);
    for (const { id, dataTypes } of accounts) {
      for (const type of dataTypes.filter((each) => !NO_SWITCH.includes(each))) {
        expect(labels.get(type), `${id} ${type}`).toBeDefined();
        expect(syncSwitches()[type]?.label, `${id} ${type}`).toBe(labels.get(type));
      }
    }
  });

  it("are not in the guide for a service that brings no doses", () => {
    const doses = Object.entries(syncSwitches()).filter(
      ([, { goesWith }]) => goesWith !== "nothing"
    );
    for (const { id, dataTypes } of connectors.filter((each) => !accounts.includes(each))) {
      const risky = doses.filter(([type]) => dataTypes.some((known) => known === type));
      expect(risky, id).toEqual([]);
    }
  });
});

describe("the small words", () => {
  const misfit = (more: Answers = {}) => {
    answer({ more: ["nightscout-uploader"], phone: ["iphone"], ...more });
    guide.reachMap();
  };

  it("name the phone for a screen reader when there is one note", () => {
    misfit();
    show(PlanMap, {});
    const words = control("Change this answer")!;
    expect(words.querySelector("[aria-hidden=true]")!.textContent).toBe("Change this answer");
    expect(words.querySelector(".sr-only")!.textContent!.trim()).toBe(
      "Change this answer: which phone shows the readings"
    );
  });

  it("keep the plan going without an app that is only an extra", () => {
    misfit();
    show(PlanMap, {});
    expect(document.querySelector("[data-misfit]")).toBeNull();
    expect(control("Start this part")).toBeDefined();
    expect(document.querySelector("[data-left-out]")!.textContent).toContain("Nightscout Uploader");
    finishAll();
    expect(guide.complete).toBe(true);
    show(OnePage, {});
    expect(text()).toContain("do not use it, and they are complete without it.");
    // Another app that does not fit is the next thing, without the extra one.
    misfit({ places: ["phone"], displays: ["nightwatch"] });
    show(PlanMap, {});
    const card = document.querySelector("[data-misfit]")!.textContent!;
    expect(card).toContain("Nightwatch");
    expect(card).not.toContain("Uploader");
    show(OnePage, {});
    expect(text()).toContain("do not use them. Before");
  });

  it("say it for one app to look at the glucose, and them for two", () => {
    answer({ more: ["nothing"], places: ["phone"], displays: ["nightwatch"] });
    show(OnePage, {});
    expect(text()).toContain("do not use it. Before");
    guide.answer("displays", ["nightwatch", "prelude"]);
    show(OnePage, {});
    expect(text()).toContain("do not use them. Before");
  });

  it.each(MORE_SOURCES.map((id) => [id] as [ProductId]))("say what %s adds", (id) => {
    answer({ phone: ["android"] });
    const option = guide.question("more").options.find((other) => other.id === id)!;
    expect(option.title).toBe(product(id).name);
    expect(option.description).toBeTruthy();
  });
});
