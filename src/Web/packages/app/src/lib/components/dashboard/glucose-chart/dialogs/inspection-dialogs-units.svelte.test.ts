import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import { page as pageState } from "$app/state";

const aps = vi.hoisted(() => ({ sensitivityRatio: undefined as number | undefined }));

vi.mock("#lib/api/generated/apsSnapshots.generated.remote.js", () => ({
  getAll: vi.fn(() =>
    remoteQuery(() => ({
      data: [
        {
          mills: Date.parse("2026-01-01T12:00:00Z"),
          enacted: true,
          currentBg: 185,
          eventualBg: 150,
          targetBg: 99,
          sensitivityRatio: aps.sensitivityRatio,
        },
      ],
    }))
  ),
}));
vi.mock("#lib/api/generated/bolusCalculations.generated.remote.js", () => ({
  getAll: vi.fn(() => remoteQuery(() => ({ data: [{ bloodGlucoseInput: 220 }] }))),
}));

import { Direction, MealPeriod } from "#lib/api/index.js";
import { BasalDeliveryOrigin, MissingTherapySetting } from "@nocturne/charts/core";
import { getAll as getApsSnapshots } from "#lib/api/generated/apsSnapshots.generated.remote.js";
import { getAll as getBolusCalculations } from "#lib/api/generated/bolusCalculations.generated.remote.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import DeliveryInspectionDialog from "./DeliveryInspectionDialog.svelte";
import GlucoseInspectionDialog from "./GlucoseInspectionDialog.svelte";
import TreatmentInspectionDialog from "./TreatmentInspectionDialog.svelte";

const timestamp = new Date("2026-01-01T12:00:00Z");

const shared = {
  open: true,
  timestamp,
  glucoseData: [],
  thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
  onClose: () => {},
};

beforeEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("inspection dialogs in the chart's units", () => {
  it("shows a glucose reading and its delta in the units given, not the viewer's", async () => {
    await render(GlucoseInspectionDialog, {
      ...shared,
      glucoseUnits: "mmol",
      glucoseValue: 120,
      glucoseColor: "green",
      previousGlucoseValue: 102,
      minutesSincePrevious: 15,
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("6.7", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText("+1.0 mmol/L in 15 min")).toBeVisible();
    await expect.element(dialog.getByText("mg/dL")).not.toBeInTheDocument();
  });

  it("says that there is no reading, with no value and no range, and shows what else is known", async () => {
    await render(GlucoseInspectionDialog, {
      ...shared,
      iob: 1.5,
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("No glucose reading at this time")).toBeVisible();
    await expect.element(dialog.getByText("1.5 U")).toBeVisible();
    await expect.element(dialog.getByText("mg/dL")).not.toBeInTheDocument();
    await expect.element(dialog.getByText(/^(Low|High|In range)$/)).not.toBeInTheDocument();
  });

  it.each([
    [1.2, "+20% (less sensitive)"],
    [0.8, "-20% (more sensitive)"],
    [1, "0% (nominal)"],
  ])("words the loop's sensitivity ratio %d as %s", async (ratio, words) => {
    aps.sensitivityRatio = ratio;
    try {
      await render(DeliveryInspectionDialog, {
        ...shared,
        isStaleBasal: false,
        hasGlucoseContext: false,
        hasTreatmentContext: false,
      });

      await expect.element(page.getByRole("dialog").getByText(words)).toBeVisible();
    } finally {
      aps.sensitivityRatio = undefined;
    }
  });

  it("writes the reading and its range in the range's text grade, and tints the badge with its fill", async () => {
    await render(GlucoseInspectionDialog, {
      ...shared,
      glucoseUnits: "mg/dl",
      glucoseValue: 60,
      glucoseColor: "var(--glucose-low)",
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });
    const style = (text: string) =>
      getComputedStyle(page.getByRole("dialog").getByText(text, { exact: true }).element());
    const probe = document.createElement("span");
    document.body.append(probe);
    const computed = (property: "color" | "backgroundColor", value: string) => {
      probe.style[property] = value;
      return getComputedStyle(probe)[property];
    };

    await expect.element(page.getByRole("dialog").getByText("60", { exact: true })).toBeVisible();
    const text = computed("color", "var(--glucose-low-text)");
    expect(style("60").color).toBe(text);
    expect(style("Low").color).toBe(text);
    expect(style("Low").backgroundColor).toBe(
      computed("backgroundColor", "color-mix(in oklab, var(--glucose-low) 20%, transparent)")
    );
    probe.remove();
  });

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows a reading %s the sensor's range as the word, with no unit",
    async (side, value, word) => {
      await render(GlucoseInspectionDialog, {
        ...shared,
        glucoseValue: value,
        outsideSensorRange: side,
        glucoseColor: "green",
        hasDeliveryContext: false,
        hasTreatmentContext: false,
      });

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText(word, { exact: true })).toBeVisible();
      await expect.element(dialog.getByText(String(value))).not.toBeInTheDocument();
      await expect.element(dialog.getByText("mg/dL")).not.toBeInTheDocument();
    }
  );

  it("shows the glucose beside a treatment as the word, with no unit", async () => {
    await render(TreatmentInspectionDialog, {
      ...shared,
      glucoseValue: 401,
      outsideSensorRange: "Above",
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("HIGH", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText(/401/)).not.toBeInTheDocument();
  });

  it("shows the loop decision's glucose in the units given, not the viewer's", async () => {
    await render(DeliveryInspectionDialog, {
      ...shared,
      glucoseUnits: "mmol",
      basalRate: 0.8,
      isStaleBasal: false,
      hasGlucoseContext: false,
      hasTreatmentContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("10.3 mmol/L")).toBeVisible();
    await expect.element(dialog.getByText("8.3 mmol/L")).toBeVisible();
    await expect.element(dialog.getByText("5.5 mmol/L")).toBeVisible();
    await expect.element(dialog.getByText("mg/dL")).not.toBeInTheDocument();
  });

  it("says HIGH and the number the loop used, and marks its forecast as an estimate", async () => {
    vi.mocked(getApsSnapshots).mockReturnValueOnce(
      remoteQuery(() => ({
        data: [
          {
            mills: timestamp.getTime(),
            currentBg: 401,
            currentBgOutsideSensorRange: "Above",
            eventualBg: 300,
            forecastIsEstimate: true,
          },
        ],
      })) as never
    );
    await render(DeliveryInspectionDialog, {
      ...shared,
      glucoseUnits: "mg/dl",
      basalRate: 0.8,
      isStaleBasal: false,
      hasGlucoseContext: false,
      hasTreatmentContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect
      .element(dialog.getByText("HIGH, loop used 401 mg/dL", { exact: true }))
      .toBeVisible();
    await expect.element(dialog.getByText("≈300 mg/dL", { exact: true })).toBeVisible();
  });

  it("shows the treatment's glucose and the bolus calculator's input in the units given", async () => {
    await render(TreatmentInspectionDialog, {
      ...shared,
      glucoseUnits: "mmol",
      bolusInsulin: 2,
      glucoseValue: 150,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("8.3 mmol/L")).toBeVisible();
    await expect.element(dialog.getByText("12.2 mmol/L")).toBeVisible();
    await expect.element(dialog.getByText("mg/dL")).not.toBeInTheDocument();
  });

  it("falls back to the viewer's units when given none", async () => {
    await render(TreatmentInspectionDialog, {
      ...shared,
      bolusInsulin: 2,
      glucoseValue: 150,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    await expect.element(page.getByRole("dialog").getByText("150 mg/dL")).toBeVisible();
  });
});

describe("treatment inspection dialog recommendation", () => {
  const labels = ["Recommended", "Recommended for carbs", "Recommended for correction"];

  it.each([
    [
      "the whole alone when it is known",
      {
        insulinRecommendation: 3.5,
        insulinRecommendationForCarbs: 3,
        insulinRecommendationForCorrection: 0.5,
      },
      { Recommended: "3.50 U" },
    ],
    [
      "the carb part under its own name",
      { insulinRecommendationForCarbs: 4 },
      { "Recommended for carbs": "4.00 U" },
    ],
    [
      "the correction part under its own name",
      { insulinRecommendationForCorrection: -0.5 },
      { "Recommended for correction": "-0.50 U" },
    ],
    [
      "both parts, and no sum of them, when a client gave no whole",
      { insulinRecommendationForCarbs: 3, insulinRecommendationForCorrection: 0.5 },
      { "Recommended for carbs": "3.00 U", "Recommended for correction": "0.50 U" },
    ],
    ["nothing when nothing is known", { insulinProgrammed: 7 }, {}],
  ] as [string, object, Record<string, string>][])(
    "shows %s",
    async (_name, calculation, shown) => {
      vi.mocked(getBolusCalculations).mockReturnValueOnce(
        remoteQuery(() => ({ data: [{ carbInput: 41, ...calculation }] })) as never
      );
      await render(TreatmentInspectionDialog, {
        ...shared,
        bolusInsulin: 2,
        hasGlucoseContext: false,
        hasDeliveryContext: false,
      });

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("41 g")).toBeVisible();
      for (const label of labels) {
        const row = dialog.getByText(label, { exact: true });
        expect(row.elements()).toHaveLength(label in shown ? 1 : 0);
        if (label in shown)
          expect(row.element().nextElementSibling?.textContent?.trim()).toBe(shown[label]);
      }
    }
  );
});

describe("treatment inspection dialog meal period", () => {
  it("words a meal period in sentence case when no food name was logged", async () => {
    await render(TreatmentInspectionDialog, {
      ...shared,
      carbGrams: 40,
      carbMealPeriod: MealPeriod.LateNight,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("40g Late night", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText("40g carbs (Late night)", { exact: true })).toBeVisible();
  });

  it("shows the food name in place of the meal period", async () => {
    await render(TreatmentInspectionDialog, {
      ...shared,
      carbGrams: 40,
      carbLabel: "Porridge",
      carbMealPeriod: MealPeriod.Breakfast,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("40g Porridge")).toBeVisible();
    await expect.element(dialog.getByText("Breakfast")).not.toBeInTheDocument();
  });
});

describe("inspection dialogs' reason for an unknown COB", () => {
  type Extra = { cob?: number; cobMissingSettings?: MissingTherapySetting[] };

  const dialogs = [
    [
      "glucose",
      (extra: Extra) =>
        render(GlucoseInspectionDialog, {
          ...shared,
          glucoseValue: 120,
          glucoseColor: "green",
          hasDeliveryContext: false,
          hasTreatmentContext: false,
          ...extra,
        }),
    ],
    [
      "treatment",
      (extra: Extra) =>
        render(TreatmentInspectionDialog, {
          ...shared,
          bolusInsulin: 2,
          hasGlucoseContext: false,
          hasDeliveryContext: false,
          ...extra,
        }),
    ],
    [
      "delivery",
      (extra: Extra) =>
        render(DeliveryInspectionDialog, {
          ...shared,
          basalRate: 0.8,
          isStaleBasal: false,
          hasGlucoseContext: false,
          hasTreatmentContext: false,
          ...extra,
        }),
    ],
  ] as const;

  const missing = [
    [[MissingTherapySetting.AbsorptionRate], "No carbs absorbed per hour"],
    [[MissingTherapySetting.CarbRatio], "No carb ratio"],
    [
      [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio],
      "No insulin action time; No carb ratio",
    ],
  ] as const;

  beforeEach(() => {
    vi.mocked(getApsSnapshots).mockReturnValueOnce(remoteQuery(() => ({ data: [] })) as never);
  });

  describe.each(dialogs)("the %s dialog", (_name, show) => {
    it.each(missing)("names what the COB lacked: %j", async (settings, label) => {
      show({ cobMissingSettings: [...settings] });

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("COB", { exact: true })).toBeVisible();
      await expect.element(dialog.getByText(label)).toBeVisible();
    });

    it("shows no COB row when it has no reason to give", async () => {
      show({});

      const dialog = page.getByRole("dialog");
      await expect.element(dialog).toBeVisible();
      await expect.element(dialog.getByText("COB", { exact: true })).not.toBeInTheDocument();
    });
  });

  it.each(dialogs.filter(([name]) => name !== "delivery"))(
    "the %s dialog shows the COB it has, not the reason",
    async (_name, show) => {
      show({ cob: 24, cobMissingSettings: [MissingTherapySetting.CarbRatio] });

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("24 g")).toBeVisible();
      await expect.element(dialog.getByText("No carb ratio")).not.toBeInTheDocument();
    }
  );
});

describe("inspection dialogs' reason for an unknown IOB", () => {
  type Extra = { iob?: number; iobMissingSettings?: MissingTherapySetting[] };

  const dialogs = [
    [
      "glucose",
      (extra: Extra) =>
        render(GlucoseInspectionDialog, {
          ...shared,
          glucoseValue: 120,
          glucoseColor: "green",
          hasDeliveryContext: false,
          hasTreatmentContext: false,
          ...extra,
        }),
    ],
    [
      "treatment",
      (extra: Extra) =>
        render(TreatmentInspectionDialog, {
          ...shared,
          bolusInsulin: 2,
          hasGlucoseContext: false,
          hasDeliveryContext: false,
          ...extra,
        }),
    ],
    [
      "delivery",
      (extra: Extra) =>
        render(DeliveryInspectionDialog, {
          ...shared,
          basalRate: 0.8,
          isStaleBasal: false,
          hasGlucoseContext: false,
          hasTreatmentContext: false,
          ...extra,
        }),
    ],
  ] as const;

  beforeEach(() => {
    vi.mocked(getApsSnapshots).mockReturnValueOnce(remoteQuery(() => ({ data: [] })) as never);
  });

  afterEach(() => {
    pageState.data = {};
  });

  describe.each([
    ["an owner", ["*"]],
    ["a reader who cannot set it", ["glucose.read", "therapy.read"]],
  ])("for %s", (_reader, effectivePermissions) => {
    it.each(dialogs)("the %s dialog says why the IOB is missing", async (_name, show) => {
      pageState.data = { effectivePermissions };
      show({ iobMissingSettings: [MissingTherapySetting.InsulinActionTime] });

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("IOB", { exact: true })).toBeVisible();
      await expect.element(dialog.getByText("No insulin action time")).toBeVisible();
      expect(dialog.getByText(/Set a rapid-acting insulin/).elements()).toHaveLength(0);
      expect(dialog.getByRole("link").elements()).toHaveLength(0);
    });
  });

  it.each(dialogs)(
    "the %s dialog shows no IOB row when it has no reason to give",
    async (_name, show) => {
      show({});

      const dialog = page.getByRole("dialog");
      await expect.element(dialog).toBeVisible();
      await expect.element(dialog.getByText("IOB", { exact: true })).not.toBeInTheDocument();
      await expect.element(dialog.getByText("No insulin action time")).not.toBeInTheDocument();
    }
  );

  it.each(dialogs)("the %s dialog shows the IOB it has, not the reason", async (_name, show) => {
    show({ iob: 1.5, iobMissingSettings: [MissingTherapySetting.InsulinActionTime] });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText(/1\.5/)).toBeVisible();
    await expect.element(dialog.getByText("No insulin action time")).not.toBeInTheDocument();
  });
});

describe("glucose inspection dialog range", () => {
  it.each([
    [200, "High"],
    [60, "Low"],
    [120, "In range"],
    [70, "In range"],
    [180, "In range"],
  ])("names the range of %s only once the thresholds are known", async (glucoseValue, range) => {
    const { rerender } = await render(GlucoseInspectionDialog, {
      ...shared,
      thresholds: null,
      glucoseValue,
      glucoseColor: "var(--muted-foreground)",
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });
    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText(String(glucoseValue), { exact: true })).toBeVisible();
    for (const name of ["High", "Low", "In range"])
      expect(dialog.getByText(name, { exact: true }).elements()).toHaveLength(0);

    await rerender({ thresholds: shared.thresholds });
    await expect.element(dialog.getByText(range, { exact: true })).toBeVisible();
  });
});

describe("inspection dialogs' names for enum values", () => {
  const showGlucose = (extra: object) =>
    render(GlucoseInspectionDialog, {
      ...shared,
      glucoseValue: 120,
      glucoseColor: "green",
      hasDeliveryContext: false,
      hasTreatmentContext: false,
      ...extra,
    });
  const showDelivery = (extra: object) =>
    render(DeliveryInspectionDialog, {
      ...shared,
      basalRate: 0.8,
      isStaleBasal: false,
      hasGlucoseContext: false,
      hasTreatmentContext: false,
      ...extra,
    });

  it.each([
    ["glucose", "pump mode", showGlucose, { pumpMode: "EaseOff" }, "Ease off", "EaseOff"],
    ["glucose", "override", showGlucose, { overrideState: "EaseOff" }, "Ease off", "EaseOff"],
    ["glucose", "activity", showGlucose, { activityStates: ["EaseOff"] }, "Ease off", "EaseOff"],
    [
      "glucose",
      "direction",
      showGlucose,
      { direction: Direction.FortyFiveUp },
      "rising slowly",
      Direction.FortyFiveUp,
    ],
    ["delivery", "pump mode", showDelivery, { pumpMode: "EaseOff" }, "Ease off", "EaseOff"],
    ["delivery", "override", showDelivery, { overrideState: "EaseOff" }, "Ease off", "EaseOff"],
    ["delivery", "activity", showDelivery, { activityStates: ["EaseOff"] }, "Ease off", "EaseOff"],
  ] as const)("the %s dialog words its %s", async (_dialog, _row, show, extra, label, raw) => {
    show(extra);

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText(label, { exact: true })).toBeVisible();
    expect(dialog.element().textContent).not.toContain(raw);
  });

  it("the delivery dialog names an unknown delivery where it has no pump mode", async () => {
    await showDelivery({});

    await expect
      .element(page.getByRole("dialog").getByText("Unknown", { exact: true }))
      .toBeVisible();
  });
});

describe("the glucose dialog's range badge", () => {
  it("is in the reading's own color", async () => {
    await render(GlucoseInspectionDialog, {
      ...shared,
      glucoseValue: 65,
      glucoseColor: "rgb(1, 2, 3)",
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });

    const badge = page.getByRole("dialog").getByText("Low", { exact: true });
    await expect.element(badge).toBeVisible();
    expect(getComputedStyle(badge.element()).color).toBe("rgb(1, 2, 3)");
  });
});

describe("inspection dialogs' delivery", () => {
  const loop = { scheduledBasalRate: 0.8, basalOrigin: BasalDeliveryOrigin.Algorithm };
  const suspended = {
    basalRate: 0,
    scheduledBasalRate: 0.8,
    basalOrigin: BasalDeliveryOrigin.Suspended,
  };
  const showGlucose = (extra: object) =>
    render(GlucoseInspectionDialog, {
      ...shared,
      glucoseValue: 120,
      glucoseColor: "green",
      hasDeliveryContext: true,
      hasTreatmentContext: false,
      ...extra,
    });
  const showDelivery = (extra: object) =>
    render(DeliveryInspectionDialog, {
      ...shared,
      isStaleBasal: false,
      hasGlucoseContext: false,
      hasTreatmentContext: false,
      ...extra,
    });
  const snapshotOnce = (snapshot: object) =>
    vi
      .mocked(getApsSnapshots)
      .mockReturnValueOnce(remoteQuery(() => ({ data: [snapshot] })) as never);

  it("the glucose dialog gives the delivered rate, with the schedule's beside it", async () => {
    await showGlucose({ basalRate: 2, ...loop });

    await expect
      .element(page.getByRole("dialog").getByText("2.00 U/hr (sched: 0.80)", { exact: true }))
      .toBeVisible();
  });

  it("the glucose dialog shows an IOB of 0 and a suspended pump's rate of 0", async () => {
    await showGlucose({ iob: 0, ...suspended });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("0.0 U", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText("0.00 U/hr", { exact: true })).toBeVisible();
  });

  it("the delivery dialog is headed by the delivered rate, not the schedule's", async () => {
    await showDelivery({ basalRate: 2, ...loop });

    const dialog = page.getByRole("dialog");
    await expect
      .element(dialog.getByRole("heading"))
      .toMatchTextContent(/^\s*2\.00 U\/hr\s*Auto\s*$/);
    await expect.element(dialog.getByText("Scheduled: 0.80 U/hr")).toBeVisible();
  });

  it("the delivery dialog heads a suspended pump with 0 and Suspended", async () => {
    await showDelivery(suspended);

    await expect
      .element(page.getByRole("dialog").getByRole("heading"))
      .toMatchTextContent(/^\s*0\.00 U\/hr\s*Suspended\s*$/);
  });

  it.each([
    [true, "Enacted"],
    [false, "Suggested only"],
  ])("the delivery dialog names a loop decision with enacted %s", async (enacted, status) => {
    snapshotOnce({ mills: timestamp.getTime(), enacted });
    await showDelivery({ basalRate: 0.8 });

    await expect
      .element(page.getByRole("dialog"))
      .toMatchTextContent(new RegExp(`Status\\s*${status}`));
  });

  it("the delivery dialog splits a loop decision's IOB into its basal and bolus parts", async () => {
    snapshotOnce({
      mills: timestamp.getTime(),
      enacted: true,
      iob: 2.4,
      basalIob: 0.3,
      bolusIob: 2.1,
    });
    await showDelivery({ basalRate: 0.8 });

    await expect
      .element(page.getByRole("dialog"))
      .toMatchTextContent(/IOB\s*2\.40 U\s*\(basal 0\.30\s*,\s*bolus 2\.10\)/);
  });

  it("the delivery dialog says that a rate from before the last pump sync can be out of date", async () => {
    const { rerender } = await showDelivery({ basalRate: 0.8, isStaleBasal: true });
    const notice = page.getByRole("dialog").getByText(/possibly out of date/);
    await expect.element(notice).toBeVisible();

    await rerender({ isStaleBasal: false });
    await expect.element(notice).not.toBeInTheDocument();
  });
});

describe("an extended bolus that two sources report", () => {
  it("is named in the delivery dialog with the bolus that includes it", async () => {
    const delivery = {
      ...shared,
      basalRate: 2.5,
      scheduledBasalRate: 1,
      basalOrigin: BasalDeliveryOrigin.ExtendedBolus,
      isStaleBasal: false,
      hasGlucoseContext: false,
      hasTreatmentContext: false,
    };
    const { rerender } = await render(DeliveryInspectionDialog, {
      ...delivery,
      basalCountedByBolus: { insulin: 5, time: timestamp },
    });
    const said = page
      .getByRole("dialog")
      .getByText(/The bolus of 5\.00U at .+ includes the insulin above the scheduled basal/);
    await expect.element(said).toBeVisible();

    await rerender({ basalCountedByBolus: undefined });
    await expect.element(said).not.toBeInTheDocument();
  });

  it("is named in the treatment dialog as shown in the basal area", async () => {
    const { rerender } = await render(TreatmentInspectionDialog, {
      ...shared,
      bolusInsulin: 5,
      extendedPartInBasal: true,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });
    const said = page.getByRole("dialog").getByText(/It is the same insulin/);
    await expect.element(said).toBeVisible();

    await rerender({ extendedPartInBasal: false });
    await expect.element(said).not.toBeInTheDocument();
  });
});

describe("treatment inspection dialog's bolus calculation", () => {
  it("gives the recommended, the programmed and the split amounts each as its own", async () => {
    vi.mocked(getBolusCalculations).mockReturnValueOnce(
      remoteQuery(() => ({
        data: [{ insulinRecommendation: 3, insulinProgrammed: 4.5, splitNow: 70, splitExt: 30 }],
      })) as never
    );
    await render(TreatmentInspectionDialog, {
      ...shared,
      bolusInsulin: 4.5,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog).toMatchTextContent(/Recommended\s*3\.00 U/);
    await expect.element(dialog).toMatchTextContent(/Programmed\s*4\.50 U/);
    await expect.element(dialog.getByText("70% now / 30% ext")).toBeVisible();
  });
});
