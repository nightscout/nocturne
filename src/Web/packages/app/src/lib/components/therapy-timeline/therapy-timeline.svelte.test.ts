import { render } from "vitest-browser-svelte";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import { tick, type Component } from "svelte";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { formatMediumDateTime } from "#lib/utils/formatting.js";
import {
  LegacyConsumableKind,
  ProfileAttribute,
  StateSpanCategory,
  type GlucoseTrace,
  type ProfileChange,
  type ProfileVersion,
} from "#lib/api/index.js";
import ChangeDetail from "./ChangeDetail.svelte";
import TimelineStage from "./TimelineStage.svelte";
import {
  BatteryIcon,
  ReservoirIcon,
  SensorIcon,
  SiteChangeIcon,
  type IconProps,
} from "#lib/components/icons/index.js";
import VersionList from "./VersionList.svelte";
import VersionRibbon from "./VersionRibbon.svelte";

beforeEach(() => {
  glucoseUnits.current = "mg/dl";
});

const hour = 3_600_000;
const from = new Date(2026, 0, 10).getTime();
const to = from + 24 * hour;
const changeAt = from + 12 * hour;

const versions: ProfileVersion[] = [
  {
    startMills: from,
    endMills: changeAt,
    profileName: "Day",
    basal: [{ timeAsSeconds: 0, value: 0.8 }],
    sensitivity: [{ timeAsSeconds: 0, value: 40 }],
    carbRatio: [{ timeAsSeconds: 0, value: 10 }],
    targets: [{ timeAsSeconds: 0, value: 90, high: 120 }],
  },
  {
    startMills: changeAt,
    endMills: to,
    profileName: "Day",
    percentage: 120,
    basal: [
      { timeAsSeconds: 0, value: 0.96 },
      { timeAsSeconds: 21_600, value: 1.2 },
    ],
    sensitivity: [{ timeAsSeconds: 0, value: 33.3333 }],
    carbRatio: [{ timeAsSeconds: 0, value: 8.3333 }],
    targets: [{ timeAsSeconds: 0, value: 90, high: 120 }],
  },
];

const edit: ProfileChange = {
  mills: changeAt,
  previousProfileName: "Day",
  profileName: "Day",
  attributes: [
    {
      attribute: ProfileAttribute.Basal,
      rows: [
        { timeAsSeconds: 0, before: 0.8, after: 0.96, changed: true },
        { timeAsSeconds: 21_600, before: 0.8, after: 0.8, changed: false },
      ],
    },
    {
      attribute: ProfileAttribute.TargetRange,
      rows: [
        {
          timeAsSeconds: 0,
          before: 90,
          beforeHigh: 120,
          after: 100,
          afterHigh: 100,
          changed: true,
        },
      ],
    },
  ],
};

const profileSwitch: ProfileChange = {
  ...edit,
  percentage: 120,
  activation: { baseProfileName: "Day", percentage: 120, enteredBy: "AAPS", notes: "Sick day" },
  attributes: [],
};

const thresholds = { low: 70, high: 180, veryLow: 54, veryHigh: 250 };

function stageProps(overrides: Record<string, unknown> = {}) {
  return {
    window: [from, to] as [number, number],
    lanes: {
      basal: [
        { startMills: from, endMills: changeAt, value: 0.8 },
        { startMills: changeAt, endMills: to, value: 0.96 },
      ],
      sensitivity: [{ startMills: from, endMills: to, value: 40 }],
      carbRatio: [{ startMills: from, endMills: to, value: 10 }],
      targets: [{ startMills: from, endMills: to, value: 90, high: 120 }],
      loop: [
        { mills: from + 0.9 * hour, sensitivityRatio: 0.8, sensitivity: 50 },
        { mills: from + hour, sensitivityRatio: 0.8, sensitivity: 50 },
        { mills: from + 1.1 * hour, sensitivityRatio: 1.25, sensitivity: 32 },
      ],
      temporaryTargets: [
        { startMills: from + 3 * hour, endMills: from + 4 * hour, value: 140, high: 160 },
      ],
    },
    glucose: {
      points: [
        { mills: from + 0.5 * hour, average: 110, min: 100, max: 130 },
        { mills: from + hour, average: 120, min: 100, max: 140 },
        { mills: from + 2 * hour, average: 150, min: 130, max: 170 },
      ],
    },
    basalDelivery: [
      { id: "a", startMills: from, endMills: from + 6 * hour, rate: 0.4 },
      { id: "b", startMills: from + 6 * hour, endMills: to, rate: 1.1 },
    ],
    pumpModes: [
      {
        id: "pm",
        state: "Automatic",
        startMills: from,
        endMills: to,
        color: "var(--pump-mode-automatic)",
      },
    ],
    overrides: [],
    activities: [],
    sleep: [
      {
        id: "s",
        state: "",
        startMills: from,
        endMills: from + 6 * hour,
        color: "var(--pump-mode-sleep)",
      },
    ],
    deviceEvents: [
      {
        id: "site",
        mills: from + 5 * hour,
        renewal: LegacyConsumableKind.Site,
      },
    ],
    changes: [edit],
    selectedChange: null,
    hidden: new Set<never>(),
    thresholds,
    ...overrides,
  };
}

/** The first and last hour of each stretch of the path that is the `index`th match. */
const stretches = (container: Element, selector: string, index = 0) => {
  const path = container.querySelectorAll<SVGPathElement>(selector)[index];
  const width = path?.ownerSVGElement?.getBoundingClientRect().width;
  if (!width) return [];
  const hourOf = (x: number) => Math.round((x / width) * 240) / 10;
  const [, ...runs] = (path.getAttribute("d") ?? "").split("M");
  return runs.map((run) => {
    const xs = [...run.matchAll(/([\d.]+),/g)].map(([, x]) => Number(x));
    return [hourOf(Math.min(...xs)), hourOf(Math.max(...xs))];
  });
};

const pointAt = (container: Element, hours: number) => {
  const stage = container.querySelector<HTMLElement>('[role="group"]')!;
  const plot = stage.querySelector<HTMLElement>(".pointer-events-none.absolute")!;
  const box = plot.getBoundingClientRect();
  stage.dispatchEvent(
    new PointerEvent("pointermove", {
      bubbles: true,
      clientX: box.left + (box.width * hours) / 24,
      clientY: box.top + 10,
    })
  );
};

describe("therapy timeline stage", () => {
  it("titles and draws each device marker by what the event renews, a pod start as a site change", async () => {
    const screen = await render(
      TimelineStage,
      stageProps({
        deviceEvents: [
          {
            id: "pod",
            mills: from + 2 * hour,
            renewal: LegacyConsumableKind.Site,
          },
          {
            id: "battery",
            mills: from + 3 * hour,
            renewal: LegacyConsumableKind.PumpBattery,
          },
          {
            id: "sensor",
            mills: from + 4 * hour,
            renewal: LegacyConsumableKind.Sensor,
          },
          {
            id: "insulin",
            mills: from + 6 * hour,
            renewal: LegacyConsumableKind.Reservoir,
          },
        ],
      })
    );

    const shapeOf = async (icon: Component<IconProps>) =>
      (await render(icon)).container.querySelector("svg")?.innerHTML;
    for (const [title, icon] of [
      ["Site change", SiteChangeIcon],
      ["Pump battery change", BatteryIcon],
      ["Sensor change", SensorIcon],
      ["Reservoir change", ReservoirIcon],
    ] as const) {
      const marker = screen.getByTitle(new RegExp(`^${title},`));
      await expect.element(marker).toBeInTheDocument();
      expect(marker.element().querySelector("svg")?.innerHTML).toBe(await shapeOf(icon));
    }
    expect(await shapeOf(SiteChangeIcon)).not.toBe(await shapeOf(SensorIcon));
  });

  it("words each span as the chart does, and an activity that only repeats its category as the category", async () => {
    const span = (id: string, state: string, category?: StateSpanCategory) => ({
      id,
      state,
      category,
      startMills: from,
      endMills: to,
      color: "",
    });
    const screen = await render(
      TimelineStage,
      stageProps({
        pumpModes: [span("p", "EaseOff")],
        overrides: [span("o", "Running")],
        activities: [
          span("a", "exercise", StateSpanCategory.Exercise),
          span("b", "Swim", StateSpanCategory.Exercise),
          span("c", "", StateSpanCategory.Travel),
        ],
      })
    );

    for (const label of ["Ease off", "Running", "Exercise", "Swim", "Travel"])
      await expect.element(screen.getByTitle(new RegExp(`^${label}, `))).toBeInTheDocument();
  });

  it("draws a lane for each schedule, the glucose and the context data, and a mark for the change", async () => {
    const onSelectChange = vi.fn();
    const screen = await render(TimelineStage, stageProps({ onSelectChange }));

    for (const lane of [
      "Basal",
      "Sensitivity",
      "Carb ratio",
      "Target",
      "Glucose",
      "Pump mode",
      "Sleep",
      "Devices",
    ]) {
      await expect.element(screen.getByText(lane, { exact: true })).toBeInTheDocument();
    }
    await expect.element(screen.getByText("Automatic", { exact: true })).toBeInTheDocument();

    await screen.getByRole("button", { name: /Profile edit/ }).click();
    expect(onSelectChange).toHaveBeenCalledWith(changeAt);
  });

  it("draws no glucose range and one neutral trace while the thresholds are not known", async () => {
    // Without targets the glucose lane is the only one the range colours could come from.
    const props = stageProps({ thresholds: null });
    props.lanes.targets = [];
    const screen = await render(TimelineStage, props);

    await expect.element(screen.getByText("Glucose", { exact: true })).toBeInTheDocument();
    await expect
      .poll(() => screen.container.querySelector("path.stroke-muted-foreground"))
      .not.toBeNull();
    expect(screen.container.querySelector('path[class*="glucose-in-range"]')).toBeNull();

    await screen.rerender({ thresholds });
    await expect
      .poll(() => screen.container.querySelectorAll('path[class*="glucose-in-range"]').length)
      .toBeGreaterThanOrEqual(3);
  });

  it("reads the values of every lane at the pointer", async () => {
    const screen = await render(TimelineStage, stageProps());
    const group = screen.getByRole("group", { name: "Therapy timeline lanes" });
    await expect.element(group).toBeInTheDocument();

    const stage = group.element() as HTMLElement;
    const plot = stage.querySelector<HTMLElement>(".pointer-events-none.absolute")!;
    const box = plot.getBoundingClientRect();
    // One hour into the window, where a loop point and a glucose bucket both sit.
    stage.dispatchEvent(
      new PointerEvent("pointermove", {
        bubbles: true,
        clientX: box.left + box.width / 24,
        clientY: box.top + 10,
      })
    );

    await expect.element(screen.getByText(/0\.40 U\/h delivered/)).toBeInTheDocument();
    await expect.element(screen.getByText(/from the loop/)).toBeInTheDocument();
    await expect.element(screen.getByText(/120 mg\/dL|6\.7 mmol\/L/).first()).toBeInTheDocument();

    stage.dispatchEvent(new PointerEvent("pointerleave"));
    await expect
      .element(
        screen.getByText("Point at the lanes, or select a time in them, to read the values.")
      )
      .toBeInTheDocument();
  });

  it("reads both edges of the target, and a temporary target in place of the scheduled one", async () => {
    const screen = await render(TimelineStage, stageProps());
    const readout = screen.getByTestId("timeline-readout");
    await expect.element(readout).toBeInTheDocument();

    pointAt(screen.container, 2);
    await expect.element(readout).toMatchTextContent("90–120 mg/dL");
    await expect.element(readout).not.toMatchTextContent("Temporary target");

    pointAt(screen.container, 3.5);
    await expect.element(readout).toMatchTextContent("140–160 mg/dL");
    await expect.element(readout).toMatchTextContent("Temporary target");
    await expect.element(readout).not.toMatchTextContent("90–120");
  });

  describe("by touch", () => {
    const loneGlucose = () => ({
      points: [
        { mills: from + hour, average: 123, min: 100, max: 140 },
        { mills: from + 2 * hour, average: 150, min: 130, max: 170 },
        { mills: from + 10 * hour, average: 200, min: 190, max: 210, startsRun: true },
      ],
    });
    const HINT = "Point at the lanes, or select a time in them, to read the values.";

    async function stage(overrides = {}) {
      const screen = await render(
        TimelineStage,
        stageProps({ glucose: loneGlucose(), ...overrides })
      );
      await expect.element(screen.getByText(HINT)).toBeInTheDocument();
      const box = screen.container
        .querySelector(".pointer-events-none.absolute")!
        .getBoundingClientRect();
      const lane = (name: string) => screen.container.querySelector(`[data-lane="${name}"] svg`)!;
      const fire = (type: string, target: Element, clientX: number, pointerType = "touch") =>
        target.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerType, clientX }));
      return {
        screen,
        lane,
        fire,
        /** What a browser sends for a tap, the leave as the finger lifts included. */
        tap(target: Element, hours: number, offsetPx = 0) {
          const x = box.left + (box.width * hours) / 24 + offsetPx;
          for (const type of ["pointerdown", "pointermove", "pointerup"]) fire(type, target, x);
          screen.container
            .querySelector('[role="group"]')!
            .dispatchEvent(new PointerEvent("pointerleave", { pointerType: "touch" }));
        },
        readout: () => screen.getByTestId("timeline-readout").element().textContent!,
        timeOf: (hours: number) => formatMediumDateTime(new Date(from + hours * hour)),
      };
    }

    it("shows the values at a tap, and keeps them after the finger lifts until the next tap", async () => {
      const { tap, lane, readout, timeOf } = await stage();

      tap(lane("glucose"), 1.1);
      await expect.poll(readout).toMatch(/123 mg\/dL|6\.8 mmol\/L/);
      expect(readout()).not.toContain(HINT);

      tap(lane("glucose"), 5);
      await expect.poll(readout).toContain(timeOf(5));
      expect(readout()).not.toMatch(/123 mg\/dL|6\.8 mmol\/L/);
    });

    it("takes a dot within a finger's width, and shows the time of the dot", async () => {
      const { tap, lane, readout, timeOf } = await stage();

      for (const side of [-20, 20]) {
        tap(lane("glucose"), 5);
        await expect.poll(readout).toContain(timeOf(5));
        tap(lane("glucose"), 10, side);
        await expect.poll(readout).toContain(timeOf(10));
        expect(readout()).toMatch(/200 mg\/dL|11\.1 mmol\/L/);
      }

      tap(lane("glucose"), 10, 30);
      await expect.poll(readout).not.toContain(timeOf(10));
      expect(readout()).not.toMatch(/200 mg\/dL|11\.1 mmol\/L/);
    });

    it("keeps the tapped time on a lane that does not hold the dot", async () => {
      const { tap, lane, readout, timeOf } = await stage();

      tap(lane("sensitivity"), 10, 20);

      await expect.poll(readout).not.toContain(HINT);
      expect(readout()).not.toContain(timeOf(10));
    });

    it.each([
      ["that scrolls the page", "pointercancel"],
      ["at the end of the page, which scrolls nothing", "pointerup"],
    ])("shows nothing for a swipe %s", async (_, end) => {
      const { fire, lane, readout } = await stage();

      fire("pointerdown", lane("glucose"), 300);
      for (const type of ["pointermove", end, "pointerleave"]) fire(type, lane("glucose"), 340);

      await tick();
      expect(readout()).toContain(HINT);
    });

    it("keeps the time when a finger taps the readout itself", async () => {
      const { screen, tap, lane, readout, timeOf } = await stage();
      tap(lane("glucose"), 5);
      await expect.poll(readout).toContain(timeOf(5));

      tap(screen.getByTestId("timeline-readout").element(), 9);

      await tick();
      expect(readout()).toContain(timeOf(5));
    });

    it("shows the values under a pen that hovers", async () => {
      const { screen, readout, timeOf } = await stage();
      const plot = screen.container.querySelector(".pointer-events-none.absolute")!;
      const { left, width } = plot.getBoundingClientRect();

      screen.container.querySelector('[role="group"]')!.dispatchEvent(
        new PointerEvent("pointermove", {
          bubbles: true,
          pointerType: "pen",
          buttons: 0,
          clientX: left + (width * 6) / 24,
        })
      );

      await expect.poll(readout).toContain(timeOf(6));
    });

    it("drops the time when the window moves away from it", async () => {
      const { screen, tap, lane, readout } = await stage();
      tap(lane("glucose"), 1);
      await expect.poll(readout).not.toContain(HINT);

      await screen.rerender({ window: [from + 5 * hour, to] });

      await expect.poll(readout).toContain(HINT);
    });
  });

  it("keeps each value in its slot and the readout one height as the pointer moves", async () => {
    const screen = await render(TimelineStage, stageProps());
    const group = screen.getByRole("group", { name: "Therapy timeline lanes" });
    await expect.element(group).toBeInTheDocument();

    const readout = screen.getByTestId("timeline-readout").element() as HTMLElement;
    const slots = () =>
      [...readout.querySelectorAll("dl > div")].map((slot) => {
        const r = slot.getBoundingClientRect();
        return {
          label: slot.querySelector("dt")?.textContent?.trim(),
          left: r.left,
          width: r.width,
        };
      });

    const idle = readout.getBoundingClientRect().height;

    // One hour in: a loop point, delivered basal and glucose, so every detail line is filled.
    pointAt(screen.container, 1);
    await expect.element(screen.getByText(/from the loop/)).toBeInTheDocument();
    const full = { height: readout.getBoundingClientRect().height, slots: slots() };

    // Three and a half hours in: a temporary target, no loop point and no glucose bucket near.
    pointAt(screen.container, 3.5);
    await expect.element(screen.getByText("Temporary target")).toBeInTheDocument();
    expect(screen.container.textContent).not.toContain("from the loop");
    const sparse = { height: readout.getBoundingClientRect().height, slots: slots() };

    expect(full.slots.map((s) => s.label)).toEqual([
      "Time",
      "Basal",
      "Sensitivity",
      "Carb ratio",
      "Target",
      "Glucose",
    ]);
    expect(sparse.slots).toEqual(full.slots);
    expect(full.height).toBe(idle);
    expect(sparse.height).toBe(idle);
  });

  describe("time that no span covers", () => {
    const DELIVERED = 'path[class*="fill-basal"]';
    const TARGET = 'path[class*="fill-glucose-in-range/25"]';
    const SCHEDULED = 'path[stroke-dasharray="4,3"]';

    const delivery = (id: string, start: number, end: number | undefined, rate: number) => ({
      id,
      startMills: from + start * hour,
      endMills: end === undefined ? undefined : from + end * hour,
      rate,
    });

    const renderDelivery = (...basalDelivery: ReturnType<typeof delivery>[]) =>
      render(TimelineStage, stageProps({ basalDelivery }));

    it("stops the delivered basal at the end of a span and starts it again at the next", async () => {
      const { container } = await renderDelivery(
        delivery("a", 0, 6, 0.4),
        delivery("b", 9, 24, 1.1)
      );

      await expect.poll(() => stretches(container, DELIVERED).flat()).toEqual([0, 6, 9, 24]);
      expect(stretches(container, DELIVERED)).toHaveLength(2);
    });

    it("reads out what the pump gave where a bolus counts a part of it", async () => {
      const linked = { ...delivery("a", 0, 6, 1), drawn: { rate: 2.5 } };
      const screen = await renderDelivery(linked);

      pointAt(screen.container, 3);
      await expect
        .element(screen.getByTestId("timeline-readout"))
        .toMatchTextContent("2.50 U/h delivered");
    });

    it("stops the delivered basal at the end of the last span", async () => {
      const { container } = await renderDelivery(
        delivery("a", 0, 6, 0.4),
        delivery("b", 6, 18, 1.1)
      );

      await expect.poll(() => stretches(container, DELIVERED)).toEqual([[0, 18]]);
    });

    it("runs a last span with no end to the end of the window", async () => {
      const { container } = await renderDelivery(delivery("a", 9, undefined, 1.1));

      await expect.poll(() => stretches(container, DELIVERED)).toEqual([[9, 24]]);
    });

    it("joins spans that touch, and spans a few seconds apart", async () => {
      const seconds = 20 / 3600;
      const { container } = await renderDelivery(
        delivery("a", 0, 6, 0.4),
        delivery("b", 6, 12 - seconds, 1.1),
        delivery("c", 12, 24, 0.7)
      );

      await expect.poll(() => stretches(container, DELIVERED)).toEqual([[0, 24]]);
    });

    it("reads no delivery in a gap, and a delivery of zero as zero", async () => {
      const screen = await renderDelivery(delivery("a", 0, 6, 0), delivery("b", 9, 24, 1.1));
      const readout = screen.getByTestId("timeline-readout");
      await expect.element(readout).toBeInTheDocument();

      pointAt(screen.container, 3);
      await expect.element(readout).toMatchTextContent("0.00 U/h delivered");

      pointAt(screen.container, 7.5);
      await expect.element(readout).not.toMatchTextContent("delivered");
      await expect.element(readout).toMatchTextContent("0.80 U/h");

      pointAt(screen.container, 10);
      await expect.element(readout).toMatchTextContent("1.10 U/h delivered");
    });

    it("draws no schedule over time that has none", async () => {
      const props = stageProps({ glucose: null });
      props.lanes.carbRatio = [
        { startMills: from, endMills: from + 6 * hour, value: 10 },
        { startMills: from + 9 * hour, endMills: to, value: 12 },
      ];
      props.lanes.targets = [
        { startMills: from, endMills: from + 8 * hour, value: 90, high: 120 },
        { startMills: from + 10 * hour, endMills: to, value: 100, high: 110 },
      ];
      const { container } = await render(TimelineStage, props);

      await expect.poll(() => stretches(container, TARGET).flat()).toEqual([0, 8, 10, 24]);
      expect(stretches(container, TARGET)).toHaveLength(2);
      // The scheduled lines are basal, sensitivity and carb ratio, in that order.
      expect(stretches(container, SCHEDULED, 0)).toEqual([[0, 24]]);
      expect(stretches(container, SCHEDULED, 2).flat()).toEqual([0, 6, 9, 24]);
    });
  });

  describe("time after which the server starts a new run", () => {
    const LOOP = "path.stroke-insulin";
    const AVERAGE = "path.stroke-glucose-in-range.stroke-2";
    const SPREAD = 'path[class*="fill-glucose-in-range/25"]';

    const cycle = (hours: number, startsRun = false) => ({
      mills: from + hours * hour,
      sensitivityRatio: 0.8,
      sensitivity: 50,
      startsRun,
    });
    const bucket = (hours: number, startsRun = false) => ({
      mills: from + hours * hour,
      average: 120,
      min: 100,
      max: 140,
      startsRun,
    });

    /** The stage without the target band, which has the colours of the glucose spread. */
    const renderPoints = async (
      loop: ReturnType<typeof cycle>[],
      glucose: ReturnType<typeof bucket>[] | null
    ) => {
      const props = stageProps({ glucose: glucose && { points: glucose } });
      props.lanes.targets = [];
      props.lanes.loop = loop;
      return render(TimelineStage, props);
    };

    it("stops the loop's sensitivity before the gap, and reads it only where it is drawn", async () => {
      const screen = await renderPoints(
        [cycle(1), cycle(1.5), cycle(2), cycle(5, true), cycle(6)],
        null
      );
      const readout = screen.getByTestId("timeline-readout");

      await expect
        .poll(() => stretches(screen.container, LOOP))
        .toEqual([
          [1, 2],
          [5, 6],
        ]);

      pointAt(screen.container, 1.8);
      await expect.element(readout).toMatchTextContent("from the loop");
      // Six minutes after the last cycle before the gap.
      pointAt(screen.container, 2.1);
      await expect.element(readout).not.toMatchTextContent("from the loop");
      pointAt(screen.container, 5.5);
      await expect.element(readout).toMatchTextContent("from the loop");
    });

    it("draws a cycle between two gaps as a dot, and reads it there", async () => {
      const screen = await renderPoints([cycle(1), cycle(2), cycle(5, true), cycle(9, true)], null);
      const readout = screen.getByTestId("timeline-readout");

      await expect
        .poll(() => screen.container.querySelectorAll("circle.fill-insulin").length)
        .toBe(2);
      pointAt(screen.container, 5);
      await expect.element(readout).toMatchTextContent("from the loop");
      pointAt(screen.container, 7);
      await expect.element(readout).not.toMatchTextContent("from the loop");
    });

    it("draws a run shorter than a dot as dots, and reads them there", async () => {
      const threeMinutes = 3 / 60;
      const screen = await renderPoints(
        [cycle(1), cycle(3), cycle(5, true), cycle(5 + threeMinutes)],
        [bucket(1), bucket(3), bucket(9, true), bucket(9 + threeMinutes)]
      );
      const readout = screen.getByTestId("timeline-readout");
      const dots = (fill: string) => screen.container.querySelectorAll(`circle.${fill}`).length;

      await expect.poll(() => dots("fill-insulin")).toBeGreaterThan(0);
      await expect.poll(() => dots("fill-glucose-in-range")).toBeGreaterThan(0);

      pointAt(screen.container, 5);
      await expect.element(readout).toMatchTextContent("from the loop");
      pointAt(screen.container, 9);
      await expect.element(readout).toMatchTextContent(/120 mg\/dL|6\.7 mmol\/L/);
      pointAt(screen.container, 7);
      await expect.element(readout).not.toMatchTextContent("from the loop");
    });

    it("stops the average glucose and its spread before the gap, and reads nothing in it", async () => {
      const screen = await renderPoints(
        [],
        [bucket(1), bucket(1.5), bucket(2), bucket(8, true), bucket(9)]
      );
      const readout = screen.getByTestId("timeline-readout");

      const drawn = [
        [1, 2],
        [8, 9],
      ];
      await expect.poll(() => stretches(screen.container, AVERAGE)).toEqual(drawn);
      expect(stretches(screen.container, SPREAD)).toEqual(drawn);

      pointAt(screen.container, 1.7);
      await expect.element(readout).toMatchTextContent(/120 mg\/dL|6\.7 mmol\/L/);
      pointAt(screen.container, 5);
      await expect.element(readout).not.toMatchTextContent(/120 mg\/dL|6\.7 mmol\/L/);
    });

    it("draws the only bucket of a window with readings", async () => {
      const screen = await renderPoints([], [bucket(3)]);

      await expect
        .poll(() => screen.container.querySelectorAll("circle.fill-glucose-in-range").length)
        .toBe(1);
      expect(screen.container.textContent).not.toContain("No glucose readings in this time.");
    });
  });

  describe("the shortest gap of the glucose lane", () => {
    const { points } = stageProps().glucose;
    const NOTE =
      "In the Glucose lane, the glucose line breaks at each gap of 21 minutes or more. It can hide shorter gaps.";

    it("is named, and names its lane", async () => {
      const screen = await render(
        TimelineStage,
        stageProps({ glucose: { points, shortestGapMinutes: 21 } })
      );

      await expect.element(screen.getByText(NOTE)).toBeVisible();
    });

    it.each<[string, Record<string, unknown>]>([
      ["the server names no length", { glucose: { points } }],
      ["there are no readings", { glucose: { points: [], shortestGapMinutes: 21 } }],
      ["the reader may not see glucose", { glucose: null }],
      [
        "the lane is hidden",
        { glucose: { points, shortestGapMinutes: 21 }, hidden: new Set(["glucose"]) },
      ],
    ])("is not named when %s", async (_, overrides) => {
      const screen = await render(TimelineStage, stageProps(overrides));

      await expect.element(screen.getByText("Devices", { exact: true })).toBeInTheDocument();
      expect(screen.container.textContent).not.toContain("gap");
    });

    it("moves no lane when it appears", async () => {
      const screen = await render(TimelineStage, stageProps({ glucose: { points } }));
      const lanes = ["Basal", "Glucose", "Pump mode", "Devices"];
      const tops = () =>
        lanes.map((lane) =>
          Math.round(
            screen.getByText(lane, { exact: true }).element().getBoundingClientRect().top -
              screen.getByRole("group").element().getBoundingClientRect().top
          )
        );
      await expect.element(screen.getByText("Devices", { exact: true })).toBeInTheDocument();
      const before = tops();

      await screen.rerender({ glucose: { points, shortestGapMinutes: 21 } });
      await expect.element(screen.getByText(NOTE)).toBeVisible();

      expect(tops()).toEqual(before);
    });
  });

  it("leaves out a group that is hidden and says when no profile is recorded", async () => {
    const screen = await render(
      TimelineStage,
      stageProps({
        hidden: new Set(["glucose", "pump", "life", "devices"]),
        lanes: { basal: [], sensitivity: [], carbRatio: [], targets: [] },
      })
    );

    await expect
      .element(screen.getByText("No profile is recorded for this time."))
      .toBeInTheDocument();
    expect(screen.container.textContent).not.toContain("Pump mode");
    expect(screen.container.textContent).not.toContain("Devices");
  });
});

describe("version ribbon", () => {
  it("draws a block per version and selects a change from its mark", async () => {
    const onSelectChange = vi.fn();
    const screen = await render(VersionRibbon, {
      range: [from, to],
      versions,
      changes: [profileSwitch],
      glucose: {
        points: [
          { mills: from + hour, average: 120, min: 100, max: 140 },
          { mills: from + 2 * hour, average: 150, min: 130, max: 170 },
        ],
      },
      window: [from, from + 6 * hour],
      selectedChange: null,
      onSelectChange,
    });

    await expect.element(screen.getByText("Day 120%")).toBeInTheDocument();
    await screen.getByRole("button", { name: /Profile switch/ }).click();
    expect(onSelectChange).toHaveBeenCalledWith(changeAt);
  });

  it("draws no glucose over a gap the server marks", async () => {
    const bucket = (hours: number, startsRun = false) => ({
      mills: from + hours * hour,
      average: 120,
      min: 100,
      max: 140,
      startsRun,
    });
    const { container } = await render(VersionRibbon, {
      range: [from, to],
      versions,
      changes: [],
      glucose: { points: [bucket(1), bucket(2), bucket(8, true), bucket(9)] },
      window: null,
      selectedChange: null,
    });

    const drawn = [
      [1, 2],
      [8, 9],
    ];
    await expect.poll(() => stretches(container, "path.stroke-glucose-in-range")).toEqual(drawn);
    expect(stretches(container, 'path[class*="fill-glucose-in-range/20"]')).toEqual(drawn);
  });

  describe("the shortest gap", () => {
    const points = [{ mills: from + hour, average: 120, min: 100, max: 140 }];
    const renderGap = (glucose: GlucoseTrace | null) =>
      render(VersionRibbon, {
        range: [from, to],
        versions,
        changes: [],
        glucose,
        window: null,
        selectedChange: null,
      });

    it.each([
      [21, "21 minutes"],
      [60, "1 hour"],
      [300, "5 hours"],
      [1140, "19 hours"],
      [1440, "1 day"],
      [2880, "2 days"],
    ])("names %i minutes as %s", async (shortestGapMinutes, length) => {
      const screen = await renderGap({ points, shortestGapMinutes });

      await expect
        .element(
          screen.getByText(
            `In this strip, the glucose line breaks at each gap of ${length} or more. It can hide shorter gaps.`
          )
        )
        .toBeVisible();
    });

    it.each<[string, GlucoseTrace | null]>([
      ["the server names no length", { points }],
      ["the server sends null", { points, shortestGapMinutes: null! }],
      ["there are no readings", { points: [], shortestGapMinutes: 300 }],
      ["the reader may not see glucose", null],
    ])("says nothing when %s", async (_, glucose) => {
      const screen = await renderGap(glucose);

      await expect.element(screen.getByText("Day 120%")).toBeInTheDocument();
      expect(screen.container.textContent).not.toContain("gap");
    });
  });

  it("moves the window to where the track is pressed, inside the range", async () => {
    const onWindowMove = vi.fn();
    const screen = await render(VersionRibbon, {
      range: [from, to],
      versions,
      changes: [],
      glucose: null,
      window: [from, from + 6 * hour],
      selectedChange: null,
      onWindowMove,
    });

    const track = screen.container.querySelector<HTMLElement>('[role="presentation"]')!;
    const box = track.getBoundingClientRect();
    const at = (fraction: number) => ({
      bubbles: true,
      button: 0,
      pointerId: 1,
      clientX: box.left + box.width * fraction,
      clientY: box.top + 4,
    });
    track.setPointerCapture = () => {};
    track.dispatchEvent(new PointerEvent("pointerdown", at(0.5)));
    track.dispatchEvent(new PointerEvent("pointermove", at(0.99)));
    track.dispatchEvent(new PointerEvent("pointerup", at(0.99)));

    expect(onWindowMove).toHaveBeenCalledTimes(1);
    expect(onWindowMove.mock.calls[0][0]).toBe(to - 6 * hour);
  });
});

describe("version list", () => {
  it("lists versions newest first and opens the change that started one", async () => {
    const onSelectChange = vi.fn();
    const screen = await render(VersionList, {
      versions,
      changeTimes: new Set([changeAt]),
      selectedChange: null,
      onSelectChange,
    });

    const rows = screen.container.querySelectorAll("tbody tr");
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain("Day 120%");

    await screen.getByRole("button", { name: "Day 120%" }).click();
    expect(onSelectChange).toHaveBeenCalledWith(changeAt);
    expect(screen.container.querySelectorAll("tbody button")).toHaveLength(1);
  });

  it("draws each schedule in its own column, with a step at its own time and the target as a band", async () => {
    const stepAt = (hours: number, value: number, high?: number) => [
      { timeAsSeconds: 0, value, high },
      { timeAsSeconds: hours * 3600, value: value * 1.25, high },
    ];
    const { container } = await render(VersionList, {
      versions: [
        {
          startMills: from,
          endMills: to,
          profileName: "Day",
          basal: stepAt(6, 0.8),
          sensitivity: stepAt(8, 40),
          carbRatio: stepAt(12, 10),
          targets: stepAt(18, 80, 160),
        },
      ],
      changeTimes: new Set<number>(),
      selectedChange: null,
    });

    /** The hours at which the line of each column changes its value. */
    const steps = () =>
      [...container.querySelectorAll<SVGPathElement>("tbody td path.stroke-2")].map((path) => {
        const width = path.ownerSVGElement!.getBoundingClientRect().width;
        const points = [...(path.getAttribute("d") ?? "").matchAll(/([\d.]+),([\d.]+)/g)];
        return points
          .filter(([, x, y], i) => i > 0 && x === points[i - 1][1] && y !== points[i - 1][2])
          .map(([, x]) => Math.round((Number(x) / width) * 24));
      });
    await expect.poll(steps).toEqual([[6], [8], [12], [18]]);

    const target = container.querySelectorAll("tbody td")[3];
    const band = target.querySelector<SVGPathElement>('path[class*="fill-glucose-in-range"]')!;
    // From 80 to 160 on a scale from 0 to 176, less the paddings.
    const share = band.getBBox().height / band.ownerSVGElement!.getBoundingClientRect().height;
    expect(share).toBeCloseTo(0.39, 1);
  });
});

describe("change detail", () => {
  it("shows the values before and after an edit and the glucose either side", async () => {
    const screen = await render(ChangeDetail, {
      change: edit,
      glucose: {
        before: {
          startMills: from - 7 * 24 * hour,
          endMills: changeAt,
          readings: 2000,
          average: 144,
          timeInRange: 81.2,
        },
        after: { startMills: changeAt, endMills: changeAt, readings: 0 },
      },
    });

    await expect.element(screen.getByRole("heading", { name: "Profile edit" })).toBeInTheDocument();
    await expect.element(screen.getByText("0.96")).toBeInTheDocument();
    await expect.element(screen.getByText("81%")).toBeInTheDocument();
    await expect.element(screen.getByText("No readings")).toBeInTheDocument();
  });

  it("shows each row of a target at its own time, with both edges before and after", async () => {
    const screen = await render(ChangeDetail, {
      change: {
        ...edit,
        attributes: [
          {
            attribute: ProfileAttribute.TargetRange,
            rows: [
              {
                timeAsSeconds: 23_400,
                before: 90,
                beforeHigh: 120,
                after: 95,
                afterHigh: 110,
                changed: true,
              },
            ],
          },
        ],
      },
      glucose: null,
    });

    await expect
      .element(screen.getByRole("row").nth(1))
      .toMatchTextContent(/^\s*6:30 AM\s*90–120\s*95–110\s*$/);
  });

  it("names a switch, its source and its note, and leaves glucose out for a viewer who cannot read it", async () => {
    const screen = await render(ChangeDetail, { change: profileSwitch, glucose: null });

    await expect
      .element(screen.getByRole("heading", { name: "Profile switch" }))
      .toBeInTheDocument();
    await expect.element(screen.getByText("Source: AAPS")).toBeInTheDocument();
    await expect.element(screen.getByText("Sick day")).toBeInTheDocument();
    await expect
      .element(screen.getByText("The schedules are the same before and after this change."))
      .toBeInTheDocument();
    expect(screen.container.textContent).not.toContain("Glucose around this change");
  });

  it("says the glucose is loading until it arrives", async () => {
    const screen = await render(ChangeDetail, { change: edit, glucose: undefined });

    await expect.element(screen.getByText("Loading…")).toBeInTheDocument();
  });
});

describe("the therapy timeline of a patient in another time zone", () => {
  // A day of Tokyo, whose midnights are at 15:00 UTC.
  const start = Date.parse("2026-01-09T15:00:00Z");
  const end = start + 24 * hour;
  const at = start + 6 * hour;

  beforeEach(() => {
    pageState.data = { reportTimeZone: "Asia/Tokyo" };
  });
  afterEach(() => {
    pageState.data = {};
  });

  it("dates the strip, its marks and its versions on the patient's clock", async () => {
    const screen = await render(VersionRibbon, {
      range: [start, end],
      versions: [{ ...versions[0], startMills: start, endMills: at }],
      changes: [{ ...edit, mills: at }],
      glucose: null,
      window: null,
      selectedChange: null,
    });

    await expect
      .element(screen.getByRole("button", { name: /^Profile edit, Jan 10, 0?6:00\sAM$/ }))
      .toBeInTheDocument();
    await expect
      .element(screen.getByTitle(/^Day, Jan 10, 12:00\sAM – Jan 10, 0?6:00\sAM$/))
      .toBeInTheDocument();
    const dates = [...screen.container.querySelectorAll('[style*="--tick-left"]')].map((tick) =>
      tick.textContent?.trim()
    );
    expect(dates[0]).toBe("Jan 10");
    expect(dates.at(-1)).toBe("Jan 11");
  });

  it("dates the version list, the change and its glucose on the patient's clock", async () => {
    const list = await render(VersionList, {
      versions: [{ ...versions[0], startMills: start, endMills: at }],
      changeTimes: new Set<number>(),
      selectedChange: null,
    });
    await expect.element(list.getByText(/^Jan 10, 2026\s+· 6 h$/)).toBeInTheDocument();

    const detail = await render(ChangeDetail, {
      change: { ...edit, mills: at },
      glucose: {
        before: { startMills: start, endMills: end },
        after: { startMills: end, endMills: end + 24 * hour },
      },
    });
    await expect.element(detail.getByText(/^Jan 10, 2026, 0?6:00\sAM$/)).toBeInTheDocument();
    await expect.element(detail.getByText(/^Jan 10 –\s+Jan 11$/)).toBeInTheDocument();
    await expect.element(detail.getByText(/^Jan 11 –\s+Jan 12$/)).toBeInTheDocument();
  });

  it("words the bars, the device marks and the pointer's time on the patient's clock", async () => {
    const screen = await render(
      TimelineStage,
      stageProps({
        window: [start, end],
        sleep: [{ id: "s", state: "", startMills: start, endMills: at, color: "" }],
        deviceEvents: [{ id: "x", mills: at, renewal: LegacyConsumableKind.Sensor }],
      })
    );

    await expect
      .element(screen.getByTitle(/^Jan 10, 12:00\sAM – Jan 10, 0?6:00\sAM/))
      .toBeInTheDocument();
    await expect
      .element(screen.getByTitle(/^Sensor change, Jan 10, 0?6:00\sAM$/))
      .toBeInTheDocument();

    pointAt(screen.container, 6);
    await expect
      .element(screen.getByTestId("timeline-readout").getByText(/^Jan 10, 2026, (5:59|6:00)\sAM$/))
      .toBeInTheDocument();
  });
});
