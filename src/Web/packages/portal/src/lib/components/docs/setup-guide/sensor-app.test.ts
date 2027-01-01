import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { planOf, readAnswers, selectedOptions, withAnswer } from "./answers.js";
import { matrix as today, readMatrix, type Matrix } from "./matrix.js";
import { pictureOf } from "./picture.svelte.js";
import { planFor } from "./plan.js";
import { SENSOR_ACCOUNT, SENSOR_APPS, onlyPhone, type ProductId } from "./products.js";
import { MAKER_APP, NO_APP, question } from "./questions.svelte.js";
import type { Answers } from "./types.js";

/** The matrix with the apps of its sensors, in the shape that its main gets later. */
const APPS_OF: Partial<Record<string, { app: string; note?: string }[]>> = {
  "dexcom-g7": ["dexcom-g7-app", "xdrip4ios", "zukka", "xdrip", "juggluco"].map((app) => ({ app })),
  "dexcom-one-plus": [{ app: "zukka" }, { app: "xdrip" }],
  "eversense-365": [{ app: "eversense-365-app" }, { app: "xdrip", note: "Reads another app." }],
  "guardian-4": [{ app: "minimed-mobile" }],
};
const later = readMatrix({
  ...catalog,
  sensors: catalog.sensors.map((sensor) => ({ ...sensor, apps: APPS_OF[sensor.id] })),
  apps: [
    { id: "dexcom-g7-app", name: "Dexcom G7", maker: "Dexcom", roles: ["sensor"], platforms: [] },
    { id: "xdrip", name: "xDrip+", maker: "xDrip project", roles: ["sensor"], platforms: [] },
  ],
});

const G7: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  insulin: ["none"],
  hosting: ["hosted"],
};
const read = (more: Answers = {}, from: Matrix = later) =>
  readAnswers({ ...G7, ...more }, "", from);
const planned = (more: Answers = {}, from: Matrix = later) =>
  planFor(read(more, from).selections, from);
const ids = (more: Answers = {}, from: Matrix = later) =>
  planned(more, from).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
const offers = (more: Answers = {}, from: Matrix = later) =>
  question("app", read(more, from).asker).options.map(({ id }) => id);

const matrices = [
  ["the matrix of today", today],
  ["the matrix with the apps of the sensors", later],
] as const;

describe.each(matrices)("which app reads the sensor, with %s", (_, from) => {
  it.each(catalog.sensors.map(({ id }) => id))("is a question after the phone, for %s", (id) => {
    const { questions } = read({ glucose: [id] }, from);
    expect(questions.slice(questions.indexOf("glucose"))).toEqual(
      expect.arrayContaining(["phone", "app"])
    );
    expect(questions.indexOf("app")).toBe(questions.indexOf("glucose") + 2);
    expect(offers({ glucose: [id] }, from)[0]).toBe(MAKER_APP);
  });

  it("is a question for a sensor that the person does not know, and not for a meter", () => {
    expect(read({ glucose: [] }, from).questions).toContain("app");
    const meter = read({ glucose: ["meter"], app: ["xdrip"] }, from);
    expect(meter.questions).not.toContain("app");
    expect(meter.selections.products).toEqual([]);
  });

  it("offers only the apps for the phone", () => {
    const [iphone, android] = ["iphone", "android"].map((phone) =>
      offers({ phone: [phone] }, from).slice(1)
    );
    expect(iphone).toEqual(expect.arrayContaining(["xdrip4ios", "zukka"]));
    expect(android).toEqual(expect.arrayContaining(["xdrip", "juggluco"]));
    expect(iphone.map((id) => onlyPhone(id as ProductId))).not.toContain("android");
    expect(android.map((id) => onlyPhone(id as ProductId))).not.toContain("iphone");
    // An answer for another phone does not count.
    expect(read({ phone: ["android"], app: ["zukka"] }, from).selections.products).toEqual([]);
  });

  it("changes nothing in the plan when it is the app of the maker, or has no answer", () => {
    for (const { id } of [...catalog.sensors, { id: "" }]) {
      for (const start of ["new", "nightscout", "nocturne", "both"]) {
        const old = { glucose: [id], start: [start] };
        expect(planned({ ...old, app: [MAKER_APP] }, from)).toEqual(planned(old, from));
        expect(planned({ ...old, app: ["an-older-app"] }, from)).toEqual(planned(old, from));
      }
    }
    expect(ids({}, from)).toContain("dexcom+hosted/connect-in-setup");
  });

  it("asks for no account of the sensor when another app sends the readings", () => {
    const plan = planned({ app: ["zukka"] }, from);
    const steps = plan.chapters.flatMap((chapter) => chapter.steps);
    expect(steps.some(({ product }) => product === "dexcom")).toBe(false);
    expect(plan.chapters.flatMap(({ needs }) => needs)).not.toContain("dexcom-share");
    expect(plan.chapters.flatMap(({ needs }) => needs)).toContain("app-shows-glucose");
    expect(steps.find(({ kind }) => kind === "check-glucose")?.product).toBe("zukka");
    expect(steps.map(({ kind }) => kind)).toContain("enter-site-in-app");
    expect(plan.safeToStopAfter).toBe("first-reading");
  });

  it.each(catalog.sensors.map(({ id }) => id))(
    "leaves the account of %s out of each part",
    (id) => {
      const app = [SENSOR_APPS[0]];
      const own = SENSOR_ACCOUNT[id];
      for (const start of ["new", "nightscout", "nocturne"]) {
        for (const treatment of [
          { insulin: ["none"] },
          { insulin: ["pen"] },
          { insulin: ["pump"], pump: ["omnipod-dash"], runner: ["by-hand"] },
          { insulin: ["pump"], pump: ["dana-i"], runner: ["by-hand"] },
        ]) {
          const plan = planned({ glucose: [id], start: [start], app, ...treatment }, from);
          const products = plan.chapters.flatMap(({ steps }) =>
            steps.map(({ product }) => product)
          );
          expect(products).toContain(app[0]);
          if (own) expect(products).not.toContain(own);
        }
      }
    }
  );

  it("brings the glucose of a sensor that no account has", () => {
    expect(planned({ glucose: ["dexcom-one-plus"] }, from).safeToStopAfter).toBeNull();
    const plan = planned({ glucose: ["dexcom-one-plus"], app: ["xdrip"] }, from);
    expect(plan.safeToStopAfter).toBe("first-reading");
  });

  it.each([
    ["omnipod-dash", "loop"],
    ["omnipod-dash", "trio"],
    ["medtrum-nano", "aaps"],
    ["minimed-780g", "SmartGuard"],
  ])("makes no second connection when the glucose of %s comes from %s", (pump, runner) => {
    const treatment = {
      glucose: [pump === "minimed-780g" ? "guardian-4" : "dexcom-g7"],
      insulin: ["pump"],
      pump: [pump],
      runner: [runner],
      start: ["nocturne"],
    };
    // The same app with every matrix.
    const sends = (app: ProductId) => {
      const { selections } = read(treatment, from);
      return planFor({ ...selections, products: [app] }, from);
    };
    const plan = sends("xdrip");
    const products = plan.chapters.flatMap(({ steps }) => steps.map(({ product }) => product));
    expect(products).not.toContain("xdrip");
    expect(plan.covered.map(({ what }) => what)).toContain("xdrip");
  });

  it("moves an app from Nightscout after the people and screens that read it", () => {
    const plan = planned({ start: ["nightscout"], people: ["family"], app: ["zukka"] }, from);
    const order = plan.chapters.map(({ id }) => id);
    expect(order.indexOf("glucose")).toBeGreaterThan(order.indexOf("followers"));
    const [first] = plan.chapters.find(({ id }) => id === "glucose")!.steps;
    expect(first.kind).toBe("check-nobody-uses-nightscout");
    expect(plan.chapters.find(({ id }) => id === "first-reading")!.steps[0].product).toBe(
      "nightscout"
    );
  });
});

describe("the apps to select from", () => {
  it("are the ones that the matrix has for the sensor", () => {
    expect(offers()).toEqual([MAKER_APP, "xdrip4ios", "zukka", "xdrip", "juggluco", NO_APP]);
    expect(offers({ glucose: ["guardian-4"], phone: ["iphone"] })).toEqual([MAKER_APP]);
  });

  it("are all that send the glucose of a sensor, while the matrix has none", () => {
    expect(offers({}, today)).toEqual([MAKER_APP, ...SENSOR_APPS, NO_APP]);
    // The list then does not say that each of them reads this sensor.
    expect(question("app", read({}, today).asker).lead).toBeTruthy();
    expect(question("app", read({}, later).asker).lead).toBeUndefined();
    expect(offers({ glucose: ["libre2"] })).toEqual([MAKER_APP, ...SENSOR_APPS, NO_APP]);
    expect(offers({ glucose: [] })).toEqual([MAKER_APP, ...SENSOR_APPS, NO_APP]);
  });

  it("have the name of the app of the maker, and the limits, when the matrix has them", () => {
    const first = (more: Answers, from: Matrix) =>
      question("app", read(more, from).asker).options[0];
    expect(first({}, later).title).toContain("Dexcom G7");
    expect(first({}, today).title).toContain("Dexcom");
    expect(first({ glucose: ["libre2"] }, today).title).toContain("Abbott");
    const [, xdrip] = question("app", read({ glucose: ["eversense-365"] }).asker).options;
    expect(xdrip.facts).toEqual(["Reads another app."]);
  });

  it("say which version of the sensor they are for", () => {
    const variant = { id: "eu", name: "European build", apps: [{ app: "zukka" }] };
    const split = readMatrix({
      ...catalog,
      sensors: catalog.sensors.map((sensor) =>
        sensor.id === "libre2"
          ? { ...sensor, apps: [{ app: "xdrip4ios" }], variants: [variant] }
          : sensor
      ),
    });
    const [, xdrip4ios, zukka] = question(
      "app",
      read({ glucose: ["libre2"] }, split).asker
    ).options;
    expect(xdrip4ios.facts).toEqual([]);
    expect(zukka.facts).toEqual([expect.stringContaining("European build")]);
  });

  it("keep the plan of a person when a newer matrix does not list the app", () => {
    for (const { id } of catalog.sensors) {
      for (const app of SENSOR_APPS) {
        const answers = { glucose: [id], app: [app] };
        expect(ids(answers, later), `${id} ${app}`).toEqual(ids(answers, today));
        expect(offers(answers, later)).toContain(app);
      }
    }
    const { options } = question("app", read({ app: ["glucotracker"] }).asker);
    expect(options.find(({ id }) => id === "glucotracker")).toMatchObject({
      id: "glucotracker",
      facts: [expect.any(String)],
    });
  });
});

describe("the picture", () => {
  const picture = (answers: Answers) => {
    const reading = readAnswers({ ...G7, ...answers });
    return pictureOf(reading, { ...G7, ...answers }, planOf(reading, []));
  };

  it("has the app between the sensor and Nocturne", () => {
    const { sends, through } = picture({ app: ["zukka"] });
    expect(sends[0]).toMatchObject({ id: "app", title: "Zukka", needs: ["zukka"] });
    expect(through.map(({ id }) => id)).toEqual(["sensor"]);
  });

  it("says that a receiver sends nothing, and not when another source has the glucose", () => {
    const detail = (more: Answers) =>
      picture({ phone: ["none"], app: [NO_APP], ...more }).sends.find(({ id }) => id === "sensor")
        ?.detail;
    expect(detail({})).toBeTruthy();
    expect(
      detail({ insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"] })
    ).toBeUndefined();
    expect(detail({ phone: ["iphone"], app: [MAKER_APP] })).toBeUndefined();
  });

  it("has no empty place for glucose that an app brings", () => {
    const { sends } = picture({ glucose: [], app: ["zukka"] });
    expect(sends.map(({ id }) => id)).toEqual(["app"]);
  });

  it("does not change for the app of the maker", () => {
    expect(picture({ app: [MAKER_APP] })).toEqual(picture({}));
  });

  it("leaves out an app that another system stands in for", () => {
    const loop = { insulin: ["pump"], pump: ["omnipod-dash"], runner: ["loop"] };
    expect(picture({ ...loop, app: ["zukka"] })).toEqual(picture(loop));
    const own = {
      glucose: ["guardian-4"],
      insulin: ["pump"],
      pump: ["minimed-780g"],
      runner: ["SmartGuard"],
    };
    expect(picture({ ...own, app: ["xdrip"] })).toEqual(picture(own));
  });
});

it("shows the selected app as the answer", () => {
  const reading = read({ app: ["zukka"] });
  expect(selectedOptions(reading, { ...G7, app: ["zukka"] }, "app").map(({ id }) => id)).toEqual([
    "zukka",
  ]);
});

describe("another sensor", () => {
  const after = (app: string[], from: string[], to: string, matrix: Matrix = later) =>
    withAnswer({ glucose: from, app }, "glucose", [to], matrix).app;

  it("keeps the app that reads both, and asks again for each other one", () => {
    expect(after(["zukka"], ["dexcom-g7"], "dexcom-one-plus")).toEqual(["zukka"]);
    expect(after(["zukka"], ["dexcom-g7"], "guardian-4")).toEqual([]);
    expect(after([MAKER_APP], ["dexcom-g7"], "guardian-4")).toEqual([MAKER_APP]);
    // Nobody knows which apps read the new sensor.
    expect(after(["zukka"], ["dexcom-g7"], "libre2", today)).toEqual([]);
  });

  it("asks when there was no sensor, and changes nothing for the same one", () => {
    expect(after([MAKER_APP], [], "dexcom-g7")).toEqual([]);
    expect(after([MAKER_APP], ["meter"], "dexcom-g7")).toEqual([]);
    expect(after(["spike"], ["dexcom-g7"], "dexcom-g7")).toEqual(["spike"]);
    expect(
      withAnswer({ glucose: ["libre2"] }, "glucose", ["dexcom-g7"], later).app
    ).toBeUndefined();
  });
});

describe.each(matrices)("a person without a phone, with %s", (_, from) => {
  const NONE: Answers = { phone: ["none"], app: [NO_APP] };
  const kinds = (more: Answers) =>
    planned(more, from).chapters.flatMap(({ steps }) => steps.map(({ kind }) => kind));

  it("gets an answer for a receiver first, and no list of phone apps", () => {
    for (const { id } of catalog.sensors) {
      expect(offers({ glucose: [id], phone: ["none"] }, from)).toEqual([NO_APP, MAKER_APP]);
    }
    const { lead } = question("app", read({ phone: ["none"] }, from).asker);
    expect(lead).toBeUndefined();
    // With a phone, the app on it shows the readings.
    for (const phone of ["iphone", "android"]) {
      expect(offers({ phone: [phone] }, from)).not.toContain(NO_APP);
      expect(read({ phone: [phone], app: [NO_APP] }, from).selections.noApp).toBe(false);
    }
  });

  it.each(catalog.sensors.map(({ id }) => id))("waits for no reading of %s", (id) => {
    for (const start of ["new", "nocturne"]) {
      const plan = planned({ ...NONE, glucose: [id], start: [start] }, from);
      const reading = plan.chapters.find((chapter) => chapter.id === "first-reading")!;
      expect(reading).toMatchObject({ status: "not-yet", waitsFor: ["glucose"], steps: [] });
      expect(plan.safeToStopAfter).toBeNull();
      const products = plan.chapters.flatMap(({ steps }) => steps.map(({ product }) => product));
      expect(products).not.toContain(SENSOR_ACCOUNT[id]);
      expect(plan.chapters.find((chapter) => chapter.id === "alerts")!.limits).toEqual([
        "no-glucose-alerts",
      ]);
    }
    expect(kinds({ ...NONE, glucose: [id] })).toContain("skip-source-in-setup");
    expect(kinds({ ...NONE, glucose: [id] })).not.toContain("finish-first-run");
  });

  it("keeps the readings that another source has", () => {
    const pump = (id: string, runner: string) => ({
      insulin: ["pump"],
      pump: [id],
      runner: [runner],
    });
    const first = (more: Answers) =>
      planned({ ...NONE, ...more }, from)
        .chapters.find(({ id }) => id === "first-reading")!
        .steps.find(({ kind }) => kind === "check-glucose")?.product;
    // Loop runs on a phone, so one of the two answers is wrong, and the guide asks.
    expect(first(pump("omnipod-dash", "loop"))).toBeUndefined();
    // The account of the pump has them late.
    expect(first(pump("tslim-x2", "Control-IQ"))).toBe("tandem");
    expect(first({ start: ["nightscout"] })).toBe("nightscout");
    // Nobody checked CareLink without a phone, so only the insulin part has it.
    const own = { glucose: ["guardian-4"], ...pump("minimed-780g", "SmartGuard") };
    expect(first(own)).toBeUndefined();
    const plan = planned({ ...NONE, ...own }, from);
    const insulin = plan.chapters.find(({ id }) => id === "insulin")!;
    expect(insulin.steps[0].product).toBe("carelink");
  });

  it("does not turn Nightscout off before another way has the glucose", () => {
    const plan = planned({ ...NONE, start: ["nightscout"] }, from);
    const off = plan.chapters.find(({ id }) => id === "turn-off-nightscout")!;
    expect(off).toMatchObject({ status: "not-yet", waitsFor: ["glucose"] });
  });

  it("is asked again when there is a phone, and the other way round", () => {
    const after = (before: string, app: string, now: string) =>
      withAnswer({ ...G7, phone: [before], app: [app] }, "phone", [now], from).app;
    expect(after("none", NO_APP, "iphone")).toEqual([]);
    expect(after("iphone", MAKER_APP, "none")).toEqual([]);
    // It stays, and the guide says that it does not fit.
    expect(after("iphone", "zukka", "none")).toEqual(["zukka"]);
    expect(after("none", NO_APP, "none")).toEqual([NO_APP]);
    expect(after("iphone", MAKER_APP, "android")).toEqual([MAKER_APP]);
  });
});

it("names Loop, Trio and AAPS in the help, because they are in a later question", () => {
  for (const phone of ["iphone", "android", "none", ""]) {
    const { help } = question("app", read({ phone: [phone] }).asker);
    const line = help.find((text) => text.includes("Loop"));
    for (const words of ["Trio", "AAPS", "later question"]) expect(line).toContain(words);
  }
});
