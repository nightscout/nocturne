import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const profiles = vi.hoisted(() => ({ edit: vi.fn(), refresh: vi.fn() }));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  editProfile: profiles.edit,
  getProfileSummary: () => ({ refresh: profiles.refresh }),
}));

import { TherapyGlucoseField } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import ProfileScheduleCard, { type ScheduleKind } from "./ProfileScheduleCard.svelte";

const KINDS: { kind: ScheduleKind; title: string; add: string }[] = [
  { kind: "basal", title: "Basal rates", add: "Set the basal rates" },
  { kind: "carbRatio", title: "Carb ratios (I:C)", add: "Set a carb ratio" },
  { kind: "sensitivity", title: "Insulin sensitivity (ISF)", add: "Set the insulin sensitivity" },
  { kind: "targetRange", title: "Target range", add: "Set the target range" },
];

const field = (name: string) => page.getByRole("spinbutton", { name });
const save = () => page.getByRole("button", { name: "Save" });

async function type(name: string, value: string) {
  await userEvent.fill(field(name), value);
  await userEvent.tab();
}

beforeEach(() => {
  glucoseUnits.current = "mmol";
  profiles.edit.mockReset().mockResolvedValue({});
  profiles.refresh.mockReset().mockResolvedValue(undefined);
});

// The units persist to localStorage, which later test files in the browser run share.
afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("ProfileScheduleCard", () => {
  it.each(KINDS)("shows $kind and offers no change without a version", async ({ kind, title }) => {
    const view = await render(ProfileScheduleCard, { kind, profileName: "Loop", entries: [] });
    await expect.element(page.getByText(title, { exact: true })).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);

    await view.rerender({ entries: [{ time: "00:00", value: 54, low: 90, high: 126 }] });
    await expect.element(page.getByRole("table")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it.each(KINDS.filter(({ kind }) => kind !== "targetRange"))(
    "adds $kind blank and sends what was typed, with the version it was read from",
    async ({ kind, title, add }) => {
      await render(ProfileScheduleCard, {
        kind,
        profileName: "Mine",
        entries: [],
        versionId: "v1",
      });
      await page.getByRole("button", { name: add }).click();

      await expect.element(field(`${title} from 00:00`)).toHaveValue(null);
      await expect.element(save()).toBeDisabled();
      await type(`${title} from 00:00`, "2.5");
      await save().click();

      await expect
        .poll(() => profiles.edit.mock.calls)
        .toEqual([
          [
            {
              profileName: "Mine",
              versionId: "v1",
              glucoseUnits: "mmol",
              [kind]: [{ time: "00:00", value: 2.5 }],
            },
          ],
        ]);
      await expect.element(save()).not.toBeInTheDocument();
    }
  );

  it("keeps the low and high fields after both are cleared, and saves once they are filled again", async () => {
    await render(ProfileScheduleCard, {
      kind: "targetRange",
      profileName: "Mine",
      entries: [{ time: "00:00", low: 90, high: 144 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: "Edit Target range" }).click();

    const low = field("Low from 00:00");
    const high = field("High from 00:00");
    await expect.element(low).toHaveValue(5);
    await userEvent.clear(low);
    await userEvent.clear(high);
    await userEvent.tab();
    await expect.element(low).toBeVisible();
    await expect.element(high).toBeVisible();
    await expect.element(save()).toBeDisabled();

    await type("Low from 00:00", "5.5");
    await expect.element(save()).toBeDisabled();
    await type("High from 00:00", "8");
    await save().click();

    await expect
      .poll(() => profiles.edit.mock.calls[0]?.[0])
      .toEqual({
        profileName: "Mine",
        versionId: "v1",
        glucoseUnits: "mmol",
        targetRange: [{ time: "00:00", low: 5.5, high: 8 }],
      });
  });

  it("opens a stored target in mmol/L on both edges, and takes a low equal to its high", async () => {
    await render(ProfileScheduleCard, {
      kind: "targetRange",
      profileName: "Mine",
      entries: [{ time: "00:00", low: 90, high: 144 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: "Edit Target range" }).click();
    await expect.element(field("Low from 00:00")).toHaveValue(5);
    await expect.element(field("High from 00:00")).toHaveValue(8);

    await type("High from 00:00", "5");

    await expect.element(field("High from 00:00")).toHaveValue(5);
    await expect.element(save()).toBeEnabled();
  });

  it.each(["carbRatio", "sensitivity"] as const)("refuses a %s of zero", async (kind) => {
    const { title } = KINDS.find((k) => k.kind === kind)!;
    await render(ProfileScheduleCard, {
      kind,
      profileName: "Mine",
      entries: [{ time: "00:00", value: 45 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: `Edit ${title}` }).click();
    await type(`${title} from 00:00`, "0");

    await expect.element(page.getByText("Each value must be greater than zero.")).toBeVisible();
    await expect.element(save()).toBeDisabled();
  });

  it("takes a basal rate of zero, which a pump can run", async () => {
    await render(ProfileScheduleCard, {
      kind: "basal",
      profileName: "Mine",
      entries: [{ time: "00:00", value: 0.8 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: "Edit Basal rates" }).click();
    await type("Basal rates from 00:00", "0");

    await expect.element(save()).toBeEnabled();
  });

  it("shows a mg/dL value as stored, so a save cannot round it", async () => {
    glucoseUnits.current = "mg/dl";
    await render(ProfileScheduleCard, {
      kind: "sensitivity",
      profileName: "Mine",
      entries: [{ time: "00:00", value: 45.5 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: /^Edit/ }).click();

    await expect.element(field("Insulin sensitivity (ISF) from 00:00")).toHaveValue(45.5);
  });

  it("says what other apps may do with the values, before the save", async () => {
    await render(ProfileScheduleCard, {
      kind: "basal",
      profileName: "Mine",
      entries: [{ time: "00:00", value: 0.8 }],
      versionId: "v1",
    });
    expect(page.getByText(/can dose with these values/).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Edit Basal rates" }).click();

    await expect
      .element(page.getByText(/An app that imports its settings from Nocturne can dose with/))
      .toBeVisible();
  });

  it.each([
    [[{ time: "00:00", value: 0.8 }], /Earlier dates keep the values they had/],
    [[], /also to earlier dates, because this profile had no values/],
  ])("says what a save does to earlier dates, for %j", async (entries, text) => {
    await render(ProfileScheduleCard, {
      kind: "basal",
      profileName: "Mine",
      entries,
      versionId: "v1",
    });
    await page.getByRole("button").click();

    await expect.element(page.getByText(text)).toBeVisible();
  });

  it("keeps the unit the values were typed in when the preference changes meanwhile", async () => {
    await render(ProfileScheduleCard, {
      kind: "sensitivity",
      profileName: "Mine",
      entries: [],
      versionId: "v1",
    });
    await page.getByRole("button", { name: "Set the insulin sensitivity" }).click();
    await type("Insulin sensitivity (ISF) from 00:00", "3");
    await expect.element(page.getByText("mmol/L/U").first()).toBeVisible();

    glucoseUnits.current = "mg/dl";
    flushSync();

    await expect.element(page.getByText("mmol/L/U").first()).toBeVisible();
    expect(page.getByText("mg/dL").elements()).toHaveLength(0);
    await expect.element(field("Insulin sensitivity (ISF) from 00:00")).toHaveValue(3);

    await save().click();
    await expect
      .poll(() => profiles.edit.mock.calls)
      .toEqual([
        [
          {
            profileName: "Mine",
            versionId: "v1",
            glucoseUnits: "mmol",
            sensitivity: [{ time: "00:00", value: 3 }],
          },
        ],
      ]);
  });

  it("flags a value that reads as the other unit", async () => {
    await render(ProfileScheduleCard, {
      kind: "sensitivity",
      profileName: "Mine",
      entries: [],
      versionId: "v1",
      wrongUnitRules: [{ field: TherapyGlucoseField.Sensitivity, glucoseUnits: "mmol", above: 25 }],
    });
    await page.getByRole("button", { name: "Set the insulin sensitivity" }).click();
    await type("Insulin sensitivity (ISF) from 00:00", "54");

    await expect.element(page.getByText(/This looks like a value in mg\/dL/)).toBeVisible();
  });

  it("checks a target by the limit of a target, and a sensitivity by its own", async () => {
    glucoseUnits.current = "mg/dl";
    const props = {
      profileName: "Mine",
      entries: [],
      versionId: "v1",
      wrongUnitRules: [
        { field: TherapyGlucoseField.Sensitivity, glucoseUnits: "mg/dl", below: 8 },
        { field: TherapyGlucoseField.Target, glucoseUnits: "mg/dl", below: 30 },
      ],
    };
    const looksWrong = page.getByText(/This looks like a value in mmol\/L/);

    const target = await render(ProfileScheduleCard, { ...props, kind: "targetRange" });
    await page.getByRole("button", { name: "Set the target range" }).click();
    await type("Low from 00:00", "20");
    await expect.element(looksWrong).toBeVisible();
    await target.unmount();

    await render(ProfileScheduleCard, { ...props, kind: "sensitivity" });
    await page.getByRole("button", { name: "Set the insulin sensitivity" }).click();
    await type("Insulin sensitivity (ISF) from 00:00", "20");
    await expect.element(save()).toBeEnabled();
    await expect.element(looksWrong).not.toBeInTheDocument();
  });

  it("sends the version the values were read from, although a newer one arrived, then shows the stored values and takes the next try", async () => {
    profiles.edit.mockRejectedValue({
      status: 409,
      body: { message: "This profile has changed since you opened it." },
    });
    const view = await render(ProfileScheduleCard, {
      kind: "basal",
      profileName: "Mine",
      entries: [{ time: "00:00", value: 0.8 }],
      versionId: "v1",
    });
    await page.getByRole("button", { name: "Edit Basal rates" }).click();
    await view.rerender({ versionId: "v2" });
    await type("Basal rates from 00:00", "0.9");
    await save().click();

    await expect.element(page.getByText(/has changed since you opened it/)).toBeVisible();
    expect(profiles.edit.mock.calls[0][0].versionId).toBe("v1");
    expect(profiles.refresh).toHaveBeenCalledOnce();

    profiles.edit.mockResolvedValue({});
    await page.getByRole("button", { name: "Edit Basal rates" }).click();
    await save().click();
    await expect.poll(() => profiles.edit.mock.calls[1]?.[0].versionId).toBe("v2");
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
  });
});
