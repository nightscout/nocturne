import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
import { allowedProps } from "#lib/analytics.js";
import { close, control, isOff, opened, press, show, text } from "#lib/test-stubs/guide-screen.js";
import ChapterDone from "./ChapterDone.svelte";
import { guide } from "./guide.svelte.js";
import type { ChapterId } from "./plan.js";
import PlanMap from "./PlanMap.svelte";
import { CHAT_APPS, PRODUCTS, product } from "./products.js";
import type { StepKind } from "./products.js";
import QuestionScreen from "./QuestionScreen.svelte";
import StepScreen from "./StepScreen.svelte";
import { chapterNeeds, stepText, type StepReader } from "./steps.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const OWN: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  phone: ["iphone"],
  app: ["maker-app"],
  insulin: ["none"],
  places: ["phone"],
  displays: ["phone-browser"],
  people: ["nobody"],
  more: ["nothing"],
  hosting: ["self-hosted"],
  server: ["linux"],
};
const TITLE = "Do you also want alerts in a chat app?";

const chapter = (id: ChapterId) => guide.plan.chapters.find((other) => other.id === id);
function finish(...ids: ChapterId[]) {
  for (const id of ids) for (const step of chapter(id)!.steps) guide.finish(step);
}
/** A person with a first reading, whose test alert is the next thing. */
function plan(more: Answers = {}) {
  for (const [id, options] of Object.entries({ ...OWN, ...more })) {
    guide.answer(id as QuestionId, options);
  }
  guide.reachMap();
  for (const { id } of guide.plan.chapters) if (id !== "alerts") finish(id);
  guide.finish(chapter("alerts")!.steps[0]);
}
function showStep(kind: StepKind, about?: string) {
  const place = guide.plan.chapters
    .flatMap(({ steps }) => steps)
    .find((step) => step.kind === kind && (!about || step.product === about))!;
  show(StepScreen, { place: guide.find(place.id)!, stuck: false });
}
const showQuestion = (id: QuestionId) => show(QuestionScreen, { id });
const ask = () => showQuestion("chat");
const lastOpened = () => opened().at(-1);

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});
afterEach(close);

describe("the question about a chat app", () => {
  it("is not one of the questions before the plan", () => {
    const seen: QuestionId[] = [];
    for (let id: QuestionId | null = "who"; id; id = guide.after(id)) {
      seen.push(id);
      guide.leaveOpen(id);
    }
    expect(seen).not.toContain("chat");
    expect(guide.topics).toHaveLength(8);
    guide.reachMap();
    expect(guide.questions).not.toContain("chat");
  });

  it("comes right after the test alert, and only then", async () => {
    plan();
    expect(guide.questions).not.toContain("chat");
    showStep("make-alert-rule");
    await press("I see this");
    expect(opened()).toEqual(["chat"]);
    expect(guide.finished(chapter("alerts")!)).toBe(true);
    expect(guide.questions).toContain("chat");
  });

  it("offers each app and Not now in the same way, one of them, without a search or a skip", async () => {
    plan();
    finish("alerts");
    ask();
    const answers = [...document.querySelectorAll<HTMLElement>("[role=radio]")];
    expect(answers.map(({ dataset }) => dataset.value)).toEqual([...CHAT_APPS, "not-now"]);
    expect(document.querySelector("input[type=search]")).toBeNull();
    for (const name of ["Search", "Skip", "Leave it open"]) expect(control(name)).toBeUndefined();
    expect(isOff("Continue")).toBe(true);
    expect(document.querySelector(".sticky.bottom-0")).toBeNull();
    // The part is finished, and an answer takes nothing back.
    await press("Telegram");
    expect(text()).not.toContain("This changes parts that you finished");
  });

  it("ends the part with Not now, and is not asked again", async () => {
    plan();
    finish("alerts");
    const before = JSON.stringify(guide.plan);
    ask();
    await press("Not now");
    await press("Continue");
    expect(lastOpened()).toBe("complete");
    expect(JSON.stringify(guide.plan)).toBe(before);
    showStep("make-alert-rule");
    await press("I see this");
    expect(lastOpened()).toBe("complete");
  });

  it("goes back to the step with the test alert", async () => {
    plan();
    finish("alerts");
    ask();
    await press("Back");
    expect(lastOpened()).toBe("step/nocturne/make-alert-rule");
  });

  it.each([
    ["self-hosted", "step/telegram/set-up-on-server"],
    ["hosted", "step/telegram/link-chat-account"],
  ])("leads to the first step of the app, %s", async (hosting, first) => {
    plan({ hosting: [hosting] });
    finish("alerts");
    const done = [...guide.done];
    const ids = () => guide.plan.chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
    const before = ids();
    ask();
    await press("Telegram");
    await press("Continue");
    expect(lastOpened()).toBe(first);
    expect(chapter("server") !== undefined).toBe(hosting === "self-hosted");
    expect(guide.done).toEqual(done);
    expect(ids()).toEqual(expect.arrayContaining(before));
  });

  it("asks a person with a site who runs it, and then goes on", async () => {
    plan({ start: ["nocturne"], hosting: [] });
    finish("alerts");
    ask();
    await press("Slack");
    await press("Continue");
    expect(lastOpened()).toBe("hosting");
    showQuestion("hosting");
    expect(text()).toContain("Where does your Nocturne run?");
    expect(text()).toContain("Set up alerts");
    for (const name of ["Save this answer", "Leave it open", "Search"]) {
      expect(control(name), name).toBeUndefined();
    }
    await press("Back");
    expect(lastOpened()).toBe("chat");
    ask();
    expect(control("Save this answer")).toBeUndefined();
    await press("Continue");
    expect(lastOpened()).toBe("hosting");
    showQuestion("hosting");
    await press("It runs on my own server");
    await press("Continue");
    expect(lastOpened()).toBe("step/slack/set-up-on-server");
  });

  it("goes on without an answer about who runs the site", async () => {
    plan({ start: ["nocturne"], hosting: [] });
    finish("alerts");
    guide.answer("chat", ["slack"]);
    showQuestion("hosting");
    await press("I'm not sure");
    await press("Continue without an answer");
    expect(guide.open).toContain("hosting");
    expect(lastOpened()).toBe("step/slack/link-chat-account");
    // A person who comes back for it later comes from the map.
    showQuestion("hosting");
    await press("Back");
    expect(lastOpened()).toBe("map");
  });

  it("takes one more app later, which has a part of its own", async () => {
    plan();
    finish("alerts");
    guide.answer("chat", ["telegram"]);
    finish("server", "alerts");
    guide.setAside(chapter("alerts")!);
    show(ChapterDone, { chapter: chapter("alerts")! });
    await press("Add another chat app");
    expect(lastOpened()).toBe("chat");
    ask();
    expect(text()).toContain("Which chat apps do you want for alerts?");
    await press("Discord");
    // "Prepare your server" gets one more step, and loses none.
    expect(text()).not.toContain("This changes parts that you finished");
    await press("Save this answer");
    expect(guide.answers.chat).toEqual(["telegram", "discord"]);
    expect(guide.finished(chapter("alerts")!)).toBe(true);
    expect(guide.aside).toEqual([]);
    expect(lastOpened()).toBe("step/discord/set-up-on-server");
    expect(chapter("more-alerts")!.steps[0].kind).toBe("add-channel-without-relay");
    ask();
    await press("Not now");
    await press("Save this answer");
    expect(guide.answers.chat).toEqual(["not-now"]);
    expect(lastOpened()).toBe("map");
    expect(chapter("more-alerts")).toBeUndefined();
  });

  it("says which finished part a removed app opens again", async () => {
    plan();
    finish("alerts");
    guide.answer("chat", ["telegram", "slack"]);
    finish("server", "alerts");
    ask();
    await press("Telegram");
    expect(text()).toContain("This changes parts that you finished: Set up alerts.");
  });

  it("does not come before the part about alerts for a caregiver", () => {
    for (const [id, options] of Object.entries({ ...OWN, who: ["caregiver"] })) {
      guide.answer(id as QuestionId, options);
    }
    guide.reachMap();
    expect(guide.questions).not.toContain("chat");
  });

  it("gives a caregiver the second channel before the test alert that needs one", () => {
    plan({ who: ["caregiver"] });
    guide.answer("chat", ["discord"]);
    expect(chapter("alerts")!.steps.map(({ kind }) => kind)).toEqual([
      "keep-device-alarms",
      "add-channel-without-relay",
      "link-chat-account",
      "make-alert-rule",
      "add-channel",
    ]);
    showStep("add-channel-without-relay");
    expect(control("Open the alert setup")).toBeDefined();
    expect(control("Open Alerts")).toBeUndefined();
  });

  it("offers a chat app to a caregiver in the step of the test alert, until they have one", async () => {
    plan({ who: ["caregiver"], hosting: ["hosted"] });
    showStep("make-alert-rule");
    await press("Select a chat app");
    expect(lastOpened()).toBe("chat");
    guide.answer("chat", ["not-now"]);
    showStep("make-alert-rule");
    expect(control("Select a chat app")).toBeDefined();
    guide.answer("chat", ["telegram"]);
    showStep("make-alert-rule");
    expect(control("Select a chat app")).toBeUndefined();
    guide.answer("who", ["self"]);
    guide.answer("chat", ["not-now"]);
    showStep("make-alert-rule");
    expect(control("Select a chat app")).toBeUndefined();
  });

  it("leads a caregiver out of a test alert that needs a chat app", async () => {
    plan({ who: ["caregiver"], viewer: ["iphone"], hosting: ["hosted"] });
    const rule = chapter("alerts")!.steps.find(({ kind }) => kind === "make-alert-rule")!;
    show(StepScreen, { place: guide.find(rule.id)!, stuck: true });
    await press("Select a chat app");
    expect(lastOpened()).toBe("chat");
    ask();
    await press("Telegram");
    await press("Continue");
    expect(lastOpened()).toBe("step/telegram/link-chat-account");
    expect(chapter("alerts")!.steps.map(({ kind }) => kind)).toEqual([
      "keep-device-alarms",
      "link-chat-account",
      "make-alert-rule",
      "add-channel",
    ]);
  });

  it("does not offer another app after the last one, or to a person who wants none", () => {
    plan();
    finish("alerts");
    for (const chat of [[...CHAT_APPS], ["not-now"]]) {
      guide.answer("chat", chat);
      show(ChapterDone, { chapter: chapter("alerts")! });
      expect(control("Add another chat app"), chat.join()).toBeUndefined();
    }
  });

  it("stays on the map for a plan from before it, which stays complete", async () => {
    plan();
    finish("alerts");
    expect(guide.complete).toBe(true);
    show(PlanMap, {});
    await press(TITLE);
    expect(lastOpened()).toBe("chat");
  });

  it("puts the apps into the picture, connected after their own test alert", () => {
    plan({ hosting: ["hosted"] });
    finish("alerts");
    guide.answer("chat", ["slack"]);
    expect(guide.picture.shows.map(({ id }) => id)).toContain("slack");
    expect(guide.connections.connected.has("slack")).toBe(false);
    finish("alerts");
    expect(guide.connections.connected.has("slack")).toBe(true);
  });
});

describe("the steps of a chat app", () => {
  const READER: StepReader = { asker: { self: true, name: "" }, hosting: "self-hosted" };
  const of = (kind: StepKind, id: (typeof PRODUCTS)[number]["id"]) =>
    stepText({ id: `${id}/${kind}`, kind, product: id }, "alerts", READER);

  it("can be counted, with the part of the later apps", () => {
    for (const kind of [
      "set-up-on-server",
      "add-channel-without-relay",
      "link-chat-account",
      "add-channel",
    ] as const) {
      for (const id of CHAT_APPS) {
        const props = { chapter: "more-alerts", step: kind, product: id, route: "new-hosted" };
        expect(allowedProps("Guide Stuck", props)).toEqual(props);
      }
    }
  });

  it("name what each of the later apps needs", () => {
    plan();
    finish("alerts");
    guide.answer("chat", ["discord", "telegram", "whatsapp"]);
    const groups = chapterNeeds(chapter("more-alerts")!);
    expect(groups.map((group) => group.of)).toEqual(["Telegram", "WhatsApp"]);
    expect(groups[1].needs).toContain("A WhatsApp account");
  });

  it("do not speak of an own server when a provider runs the site", () => {
    const part = {
      needs: product("slack").needs,
      steps: [{ id: "x", kind: "link-chat-account", product: "slack" }],
    } as const;
    const say = (hosting?: "hosted" | "self-hosted") =>
      chapterNeeds(part, hosting)
        .flatMap(({ needs }) => needs)
        .join(" ");
    expect(say("hosted")).not.toMatch(/own server|your server/);
    expect(say("self-hosted")).not.toContain("provider");
    expect(say()).toMatch(/own server.*provider/);
  });

  it("have help for more than a page that does not open", () => {
    for (const { id } of PRODUCTS.filter(
      ({ role, ownerSetsUp }) => role === "alert" && ownerSetsUp
    )) {
      expect(of("set-up-on-server", id).fixes.length, id).toBeGreaterThan(1);
      expect(of("set-up-on-server", id).sees, id).toContain("Alerts");
    }
  });

  it("say that a message from WhatsApp can fail, before the choice and in the step", () => {
    const [limit] = product("whatsapp").limits;
    expect(limit).toBeDefined();
    const option = guide.question("chat").options.find(({ id }) => id === "whatsapp")!;
    expect(option.description).toContain("24 hours");
    expect(of("add-channel", "whatsapp").body.join(" ")).toContain("24 hours");
    expect(of("add-channel", "telegram").body.join(" ")).not.toContain("24 hours");
  });

  it("say how email gets on the server, and lead to its guide and to Alerts", () => {
    plan();
    finish("alerts");
    guide.answer("chat", ["discord"]);
    showStep("add-channel-without-relay");
    expect(control("Open the email guide")?.getAttribute("href")).toBe("/docs/alerts/email");
    expect(control("Open Alerts")).toBeDefined();
    expect(text()).toContain("because it wakes nobody");
    expect(document.querySelectorAll("#docs-site")).toHaveLength(1);
  });
});
