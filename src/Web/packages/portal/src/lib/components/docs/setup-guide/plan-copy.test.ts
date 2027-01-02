import QRCode from "qrcode";
import { describe, expect, it } from "vitest";
import { planOf, readAnswers } from "./answers.js";
import { matrix } from "./matrix.js";
import { planFor, systemOptions } from "./plan.js";
import { copyFragment, endOf, isCopy, readCopy, stepMark, type PlanCopy } from "./plan-copy.js";
import { MORE_SOURCES, SENSOR_APPS } from "./products.js";
import { DISPLAYS, MAKER_APP, NO_APP, PLACE_IDS } from "./questions.svelte.js";
import type { Answers } from "./types.js";

const LARGE: Answers = {
  who: ["caregiver"],
  start: ["nightscout"],
  glucose: ["dexcom-g7"],
  phone: ["iphone"],
  app: ["zukka"],
  insulin: ["pump"],
  pump: ["omnipod-5"],
  runner: ["loop"],
  places: [...PLACE_IDS],
  displays: Object.values(DISPLAYS).flat(),
  people: ["family", "clinic"],
  more: [...MORE_SOURCES],
  chat: ["whatsapp", "discord", "telegram", "slack"],
  hosting: ["self-hosted"],
  server: ["linux"],
};
const stepsOf = (answers: Answers, done: string[] = []) =>
  planOf(readAnswers(answers), done).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));

const copyOf = (answers: Answers, more: Partial<PlanCopy> = {}): PlanCopy => ({
  answers,
  open: [],
  done: [],
  aside: [],
  mapped: true,
  ...more,
});
/** A link with its end, as somebody could write it. */
const ended = (query: string) => `#${query}&end=${endOf(new URLSearchParams(query))}`;
const sent = (copy: PlanCopy) => readCopy(copyFragment(copy));

describe("a copy of a plan", () => {
  it("arrives as it left: the answers, the open questions, the steps and the parts for later", () => {
    const done = stepsOf(LARGE).slice(0, 7);
    const copy = copyOf(LARGE, { done, aside: ["alerts"] });
    expect(sent(copy)).toEqual(copy);
    const early = copyOf({ who: ["self"] }, { open: ["glucose"], mapped: false });
    expect(sent(early)).toEqual(early);
  });

  it("keeps each kind of answer", () => {
    for (const { id } of matrix.sensors) {
      expect(sent(copyOf({ glucose: [id] }))?.answers, id).toEqual({ glucose: [id] });
    }
    for (const app of [MAKER_APP, NO_APP, ...SENSOR_APPS]) {
      expect(sent(copyOf({ app: [app] }))?.answers, app).toEqual({ app: [app] });
    }
    for (const { id: pump } of matrix.pumps) {
      for (const { id: runner } of systemOptions(pump)) {
        const answers = { insulin: ["pump"], pump: [pump], runner: [runner] };
        expect(sent(copyOf(answers))?.answers, `${pump} ${runner}`).toEqual(answers);
      }
    }
  });

  it("remembers that the first-run setup is over, also after another sensor", () => {
    const before = { glucose: ["dexcom-g7"], hosting: ["hosted"] };
    const setup = stepsOf(before).filter((id) => id.endsWith("in-setup"));
    expect(setup).toHaveLength(1);
    const after = { ...before, glucose: ["libre2"] };
    const { done } = sent(copyOf(after, { done: setup }))!;
    expect(done).toEqual(setup);
    expect(stepsOf(after, [...done])).toEqual(stepsOf(after, setup));
    expect(stepsOf(after, [...done])).not.toEqual(stepsOf(after));
  });

  it("keeps the steps of a domain of one's own, which the other device does not know yet", () => {
    const { selections } = readAnswers(LARGE);
    const idsOf = (ownDomain: boolean) =>
      planFor({ ...selections, ownDomain }).chapters.flatMap((c) => c.steps.map(({ id }) => id));
    const done = idsOf(true);
    expect(done.length).toBeGreaterThan(idsOf(false).length);
    expect(new Set(sent(copyOf(LARGE, { done }))?.done)).toEqual(new Set(done));
  });

  it("still opens a link from before the question about chat apps, with all of it", () => {
    // From the guide before that question. It has the steps of "Set up alerts" as finished.
    const hash =
      "#copy=plan&who=self&start=nightscout&glucose=dexcom-g7&phone=iphone&insulin=pump&pump=omnipod-5&runner=SmartAdjust&places=bed&displays=clock&people=nobody&hosting=self-hosted&server=linux&done=elyd4j.1olxzf.bafslv.hcvtbf.14a5zg.0rxqhb.9p2dbs.bfzyn9.93tucd.6zqes5.503k2e.5ql5mx.6xjk26.0bjmgq.37z1op.7vcu4n.5v0ej9.8tal3m.dax3f9.12fjop.907ude.h60urd.e9osin.62y9zp.gx76wc.d6s5kq.0oqddd.3jkzqj&later=followers&end=06dryp";
    const copy = readCopy(hash)!;
    expect(copy.answers.chat).toBeUndefined();
    expect(copy.done).toContain("nocturne/make-alert-rule");
    expect(copy.done).toHaveLength(
      new URLSearchParams(hash.slice(1)).get("done")!.split(".").length
    );
    // The steps can have another order now, and all of them go on to the next device.
    const again = readCopy(copyFragment(copy))!;
    expect(new Set(again.done)).toEqual(new Set(copy.done));
    expect({ ...again, done: [] }).toEqual({ ...copy, done: [] });
  });

  it("is short enough for a code that a phone can read", () => {
    const steps = stepsOf(LARGE);
    const none = copyFragment(copyOf(LARGE)).length;
    const all = copyFragment(copyOf(LARGE, { done: steps })).length;
    // Each finished step costs its mark and a separator, however long its id is.
    expect(all - none).toBe("&done=".length + steps.length * 7 - 1);
    expect(none).toBeLessThan(520);
    const { modules } = QRCode.create(
      `https://getnocturne.dev/docs/setup-guide#${"x".repeat(all)}`,
      {
        errorCorrectionLevel: "L",
      }
    );
    // In the 256 pixels of the screen, each square of the code is then at least 2 pixels wide.
    expect(modules.size).toBeLessThanOrEqual(128);
  });

  it("is refused when it is cut, at each length", () => {
    const fragment = copyFragment(
      copyOf(LARGE, { done: stepsOf(LARGE), aside: ["alerts"], open: [] })
    );
    expect(readCopy(fragment)).not.toBeNull();
    for (let length = 1; length < fragment.length; length++) {
      const cut = fragment.slice(0, length);
      expect(isCopy(cut), cut).toBe(true);
      expect(readCopy(cut), cut).toBeNull();
    }
  });

  it("opens when an app writes the same signs in another way, and not when it adds some", () => {
    const fragment = copyFragment(copyOf(LARGE));
    expect(readCopy(fragment.replaceAll(".", "%2E"))).toEqual(readCopy(fragment));
    expect(readCopy(`${fragment}.`)).toBeNull();
  });

  const ownerOfMark = new Map<string, string>();

  // Each case also compares its steps with those of the cases before it.
  it.each(
    ["new", "nightscout", "nocturne", "both"].flatMap((start) =>
      ["hosted", "self-hosted"].map((hosting) => [start, hosting])
    )
  )("does not take one step for another one: %s, %s", (start, hosting) => {
    const ids = new Set<string>();
    for (const { id } of matrix.sensors) {
      for (const pump of matrix.pumps) {
        for (const system of systemOptions(pump.id)) {
          const devices = { glucose: [id], pump: [pump.id], runner: [system.id] };
          const answers = { ...LARGE, start: [start], hosting: [hosting], ...devices };
          for (const step of stepsOf(answers)) ids.add(step);
        }
      }
    }
    expect(ids.size).toBeGreaterThan(50);
    for (const id of ids) {
      const mark = stepMark(id);
      expect(ownerOfMark.get(mark) ?? id).toBe(id);
      ownerOfMark.set(mark, id);
    }
  });

  it("does not take one step for another one: all cases together", () => {
    expect(ownerOfMark.size).toBeGreaterThan(500);
  });

  it("has nothing that is not an answer, a question, a step or a part of the guide", () => {
    const typed = "Zebedee-sam.example.com-hunter2";
    const copy = copyOf({ ...LARGE, glucose: [typed, "dexcom-g7"], displays: [typed] } as Answers, {
      done: [typed, stepsOf(LARGE)[0]],
      aside: [typed],
      open: [typed as never],
    });
    const fragment = copyFragment({ ...copy, name: typed, site: typed } as PlanCopy);
    expect(decodeURIComponent(fragment)).not.toMatch(/zebedee|example|hunter/i);
    expect(readCopy(fragment)?.answers.glucose).toEqual(["dexcom-g7"]);
  });

  it.each([
    ["nothing", ended("copy=plan")],
    ["unknown answers", ended("copy=plan&glucose=new-sensor&name=Zebedee")],
    ["no end", "#copy=plan&glucose=dexcom-g7"],
    ["another fragment", "#map"],
    ["the plan for Nocturne", "#plan=dexcom"],
  ])("is not there in a link with %s", (_, hash) => {
    expect(readCopy(hash)).toBeNull();
  });

  it("ignores what this guide does not know", () => {
    expect(
      readCopy(
        ended("copy=plan&glucose=dexcom-g7.x&who=__proto__&done=zzzzzz&later=x&open=constructor")
      )
    ).toEqual(copyOf({ glucose: ["dexcom-g7"] }));
  });
});
