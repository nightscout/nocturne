import { describe, expect, it } from "vitest";
import { misfits, planOf, readAnswers, selectedOptions, withAnswer } from "./answers.js";
import { copyFragment, readCopy, type PlanCopy } from "./plan-copy.js";
import { matrix } from "./matrix.js";
import { onlyPhone, SENSOR_APPS, type ProductId } from "./products.js";
import { answerElsewhere, MAKER_APP, NO_APP, question } from "./questions.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const DASH: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["libre3-plus"],
  insulin: ["pump"],
  pump: ["omnipod-dash"],
  places: ["phone"],
  hosting: ["hosted"],
};
const ids = (id: QuestionId, more: Answers) =>
  question(id, readAnswers({ ...DASH, ...more }).asker).options.map((option) => option.id);
const others = (id: QuestionId, more: Answers) =>
  (question(id, readAnswers({ ...DASH, ...more }).asker).otherPhone ?? []).map(({ id }) => id);
const wrong = (answers: Answers) =>
  misfits(readAnswers(answers), answers).map((m) => [m.question, m.option.id, m.about]);
const stepsOf = (answers: Answers) =>
  planOf(readAnswers(answers), []).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));

describe("the list of what runs the pump", () => {
  it("has only the apps for the phone that shows the readings", () => {
    expect(ids("runner", { phone: ["iphone"] })).toEqual(["loop", "trio", "iaps", "by-hand"]);
    expect(ids("runner", { phone: ["android"] })).toEqual(["aaps", "by-hand"]);
    expect(ids("runner", { phone: ["none"] })).toEqual(["by-hand"]);
    expect(others("runner", { phone: ["android"] })).toEqual(["loop", "trio", "iaps"]);
  });

  it.each(["iphone", "android", "none"])(
    "has no app for another phone, for each pump: %s",
    (phone) => {
      for (const { id } of matrix.pumps) {
        const all = ids("runner", { pump: [id] });
        const here = ids("runner", { pump: [id], phone: [phone] });
        const hidden = others("runner", { pump: [id], phone: [phone] });
        // Nothing gets lost: a search finds the rest.
        expect([...here, ...hidden].sort()).toEqual([...all].sort());
        for (const runner of hidden) {
          if (phone !== "none") expect(onlyPhone(runner as ProductId)).not.toBe(phone);
        }
        expect(here).toContain("by-hand");
      }
    }
  );

  it("has no app for both kinds of phone for a person without one", () => {
    const old = { runner: ["rockit"] };
    expect(ids("runner", { ...old, phone: ["android"] })).toContain("rockit");
    expect(ids("runner", { ...old, phone: ["none"] })).toEqual(["by-hand"]);
  });

  it("has each app with its phone for a person who is not sure", () => {
    const { options } = question("runner", readAnswers(DASH).asker);
    expect(options.map(({ id }) => id)).toEqual(["loop", "trio", "aaps", "iaps", "by-hand"]);
    for (const { id, description } of options.slice(0, 4)) {
      expect(description).toBe(id === "aaps" ? "An Android app" : "An iPhone app");
    }
  });
});

describe("the list of apps that read the sensor", () => {
  it("has none for a person without a phone, and both kinds for one who is not sure", () => {
    expect(ids("app", { phone: ["none"] })).toEqual([NO_APP, MAKER_APP]);
    expect(ids("app", { phone: ["none"], app: ["zukka"] })).toEqual([NO_APP, MAKER_APP]);
    expect(ids("app", {})).toEqual([MAKER_APP, ...SENSOR_APPS, NO_APP]);
  });
});

describe("the list of apps to look at the glucose", () => {
  const BOTH = ["phone-browser", "loopfollow", "prelude", "sugarmate", "nightwatch"];
  const IPHONE = ["phone-browser", "loopfollow", "sugarmate"];
  const ANDROID = ["phone-browser", "prelude", "sugarmate", "nightwatch"];

  it("follows the phone of a person who sets up for themselves", () => {
    expect(ids("displays", { phone: ["iphone"] })).toEqual(IPHONE);
    expect(ids("displays", { phone: ["android"] })).toEqual(ANDROID);
    expect(ids("displays", {})).toEqual(BOTH);
    // A receiver shows the readings, and the person can still own a phone.
    expect(ids("displays", { phone: ["none"] })).toEqual(BOTH);
  });

  it.each(["caregiver", "helper"])("follows the phone of a %s, and not of the wearer", (who) => {
    const other = { who: [who], phone: ["android"] };
    expect(ids("displays", { ...other, viewer: ["iphone"] })).toEqual(IPHONE);
    expect(ids("displays", { ...other, phone: ["iphone"], viewer: ["android"] })).toEqual(ANDROID);
    expect(ids("displays", other)).toEqual(BOTH);
    // What runs the pump is on the phone of the wearer.
    expect(ids("runner", { ...other, viewer: ["iphone"] })).toEqual(["aaps", "by-hand"]);
  });

  it("names the phone of each app that is only for one", () => {
    const { options } = question("displays", readAnswers(DASH).asker);
    const text = Object.fromEntries(options.map(({ id, description }) => [id, description]));
    expect(text.loopfollow).toBe("An iPhone app");
    expect(text.prelude).toBe("An Android app");
    expect(text.nightwatch).toBe("An Android app");
  });

  it("comes after the question about that phone, only for somebody else and a phone", () => {
    const asks = (more: Answers) => readAnswers({ ...DASH, ...more }).questions;
    const order = asks({ who: ["caregiver"] });
    expect(order.slice(order.indexOf("places"))).toEqual(
      expect.arrayContaining(["places", "viewer", "displays"])
    );
    expect(order.indexOf("viewer")).toBe(order.indexOf("places") + 1);
    expect(order.indexOf("displays")).toBe(order.indexOf("viewer") + 1);
    expect(asks({ who: ["helper"] })).toContain("viewer");
    expect(asks({})).not.toContain("viewer");
    expect(asks({ who: ["caregiver"], places: ["bed"] })).not.toContain("viewer");
  });

  it("does not use a phone that a question no longer asks for", () => {
    expect(ids("displays", { phone: ["iphone"], glucose: ["meter"] })).toEqual(BOTH);
    expect(ids("runner", { phone: ["iphone"], glucose: ["meter"] })).toContain("aaps");
  });
});

describe("a search at another question", () => {
  const found = (query: string, more: Answers, at: QuestionId = "start") =>
    answerElsewhere(at, query, readAnswers({ ...DASH, ...more }).asker);

  it("says that an app is for another phone", () => {
    expect(found("loop", { phone: ["android"] })).toMatchObject({
      title: "Loop",
      id: "runner",
      otherPhone: true,
    });
    expect(found("zukka", { phone: ["android"] })).toMatchObject({ id: "app", otherPhone: true });
    expect(found("zukka", { phone: ["iphone"] })).toMatchObject({ id: "app", otherPhone: false });
    expect(found("zukka", {})).toMatchObject({ otherPhone: false });
    expect(found("aaps", { phone: ["none"] })).toMatchObject({ id: "runner", otherPhone: true });
    const parent = { who: ["caregiver"], phone: ["iphone"], viewer: ["android"] };
    expect(found("loopfollow", parent)).toMatchObject({ id: "displays", otherPhone: true });
    expect(found("loopfollow", { ...parent, viewer: ["iphone"] })).toMatchObject({
      otherPhone: false,
    });
  });
});

describe("picks that do not fit the phone", () => {
  const LOOP: Answers = { ...DASH, phone: ["iphone"], app: ["zukka"], runner: ["loop"] };

  it("are named after a change of the phone, and no other app takes their place", () => {
    const answers = withAnswer({ ...LOOP, displays: ["loopfollow", "sugarmate"] }, "phone", [
      "android",
    ]);
    expect(wrong(answers)).toEqual([
      ["app", "zukka", "phone"],
      ["runner", "loop", "phone"],
      ["displays", "loopfollow", "phone"],
    ]);
    const reading = readAnswers(answers);
    for (const id of ["app", "runner"] as const) {
      expect(selectedOptions(reading, answers, id)).toEqual([]);
    }
    expect(reading.readers).toEqual([]);
    expect(reading.selections.system).toBeUndefined();
    expect(reading.selections.products).toEqual(["sugarmate"]);
  });

  it("fit again when the phone changes back", () => {
    for (const phone of ["android", "none"]) {
      const back = withAnswer(withAnswer(LOOP, "phone", [phone]), "phone", ["iphone"]);
      expect(back).toEqual(LOOP);
      expect(wrong(back)).toEqual([]);
    }
  });

  it("are named without a phone too, and not for a person who is not sure", () => {
    expect(wrong({ ...LOOP, phone: ["none"] }).map(([id]) => id)).toEqual(["app", "runner"]);
    expect(wrong({ ...LOOP, phone: [] })).toEqual([]);
  });

  it("follow the phone of the person who looks", () => {
    const parent = { ...LOOP, who: ["caregiver"], displays: ["nightwatch"] };
    expect(wrong(parent)).toEqual([]);
    expect(wrong({ ...parent, viewer: ["android"] })).toEqual([]);
    expect(wrong({ ...parent, viewer: ["iphone"] })).toEqual([
      ["displays", "nightwatch", "viewer"],
    ]);
  });

  it("are not there for a question that does not apply", () => {
    expect(wrong({ ...LOOP, phone: ["android"], app: [], insulin: ["pen"] })).toEqual([]);
  });

  const copyOf = (answers: Answers, done: string[]): PlanCopy => ({
    answers,
    open: [],
    done,
    aside: [],
    mapped: true,
  });

  it("let a person claim a new server, and wait only with its source", () => {
    const own = { ...LOOP, phone: ["android"], hosting: ["self-hosted"], server: ["linux"] };
    const site = (answers: Answers) =>
      planOf(readAnswers(answers), []).chapters.find(({ id }) => id === "site")!;
    expect(site(own).asks).toEqual(["app", "system"]);
    expect(site(own).steps.map(({ kind }) => kind)).toEqual(["open-site"]);
    expect(site({ ...own, hosting: ["hosted"] }).steps.map(({ kind }) => kind)).toEqual([
      "sign-up-provider",
      "open-site",
    ]);
    // The source of a person with Nightscout is Nightscout.
    expect(site({ ...own, start: ["nightscout"] })).toMatchObject({ status: "to-do", asks: [] });
  });

  it("do not stop a person who uses a meter", () => {
    const meter = { ...LOOP, glucose: ["meter"], phone: ["android"], insulin: ["none"] };
    expect(wrong(meter)).toEqual([]);
    expect(readAnswers(meter).selections.unfit).toEqual([]);
  });

  it("stay among the things that can still read Nightscout", () => {
    const moving = {
      ...LOOP,
      app: [MAKER_APP],
      runner: ["by-hand"],
      start: ["nightscout"],
      displays: ["loopfollow"],
    };
    const checks = (answers: Answers) =>
      stepsOf(answers).filter((id) => /nobody-uses|check-every-app/.test(id));
    expect(checks(moving).some((id) => id.includes("loopfollow"))).toBe(true);
    expect(checks({ ...moving, phone: ["android"] })).toEqual(checks(moving));
  });

  it("go into a copied plan, with every finished step", () => {
    const done = stepsOf(LOOP);
    expect(done.some((id) => id.includes("loop"))).toBe(true);
    const answers = { ...LOOP, phone: ["android"] };
    const copy = readCopy(copyFragment(copyOf(answers, done)))!;
    expect(copy.answers).toEqual(answers);
    expect(wrong(copy.answers).map(([id]) => id)).toEqual(["app", "runner"]);
    expect(new Set(copy.done)).toEqual(new Set(done));
  });

  it("keep the steps of an app to look at the glucose in a copied plan", () => {
    const parent = { ...LOOP, who: ["caregiver"], viewer: ["android"], displays: ["prelude"] };
    const done = stepsOf(parent);
    const copy = readCopy(copyFragment(copyOf({ ...parent, viewer: ["iphone"] }, done)))!;
    expect(wrong(copy.answers)).toEqual([["displays", "prelude", "viewer"]]);
    expect(new Set(copy.done)).toEqual(new Set(done));
  });

  it("have their finished steps in a link from before the guide looked at the phone", () => {
    // Made with the guide of commit 42903e610b: Loop and LoopFollow on an Android phone, all done.
    const hash =
      "#copy=plan&who=self&start=new&glucose=libre3-plus&phone=android&app=maker-app&insulin=pump&pump=omnipod-dash&runner=loop&places=phone&displays=loopfollow&people=nobody&hosting=hosted&done=4q7zqz.09sbg4.c6itzc.9jfc68.9hw60e.h8s315.83u3kp.93tucd.6zqes5.22s5dn.0l8n7z&end=c04mx8";
    const copy = readCopy(hash)!;
    expect(wrong(copy.answers).map(([, app]) => app)).toEqual(["loop", "loopfollow"]);
    expect(copy.done).toHaveLength(
      new URLSearchParams(hash.slice(1)).get("done")!.split(".").length
    );
  });
});

describe("another pump", () => {
  const after = (runner: string, pump: string) =>
    withAnswer({ ...DASH, runner: [runner] }, "pump", [pump]).runner;

  it("asks again for an app that no source has for it", () => {
    expect(after("iaps", "equil")).toEqual([]);
    expect(after("iaps", "omnipod-5")).toEqual(["iaps"]);
    expect(after("rockit", "equil")).toEqual([]);
    expect(after("loop", "tslim-x2")).toEqual(["loop"]);
  });
});
