import type {} from "@vitest/browser-playwright";
import { resetLocalTimeZone } from "@internationalized/date";
import { tick, type Component } from "svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import { page as pageState } from "$app/state";
import { remoteForm, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";

const { createInsulin } = vi.hoisted(() => ({ createInsulin: vi.fn() }));

let insulinsCurrent: unknown[] = [];
let catalogCurrent: unknown[] = [];
let nameMatches: Record<string, unknown> = {};
const insulinsQuery = remoteQuery(() => insulinsCurrent, { refresh: () => {} });

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => insulinsQuery,
  createInsulin: remoteForm((data: unknown) => createInsulin(data)),
}));

vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => catalogCurrent),
  getNameMatch: (params: { name: string }) =>
    remoteQuery(() => ({ formulation: nameMatches[params.name] })),
}));

import { formatDateTimeCompact } from "#lib/utils/formatting.js";
import RecordZone from "#lib/test-stubs/RecordZone.test-stub.svelte";
import TreatmentEditDialog from "./TreatmentEditDialog.svelte";
import { BolusType, GlucoseType, GlucoseUnit } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import {
  toCreateEntryInput,
  toUpdateEntryInput,
} from "#routes/(authenticated)/reports/treatments/entry-request.js";

async function openWith(record: EntryRecord | null, onSave = vi.fn()) {
  await renderDialog(TreatmentEditDialog, {
    props: { open: true, record, onClose: vi.fn(), onSave },
  });
  return onSave;
}

const mills = new Date("2026-03-01T08:30:00Z").getTime();

describe("TreatmentEditDialog", () => {
  beforeEach(() => {
    insulinsCurrent = [];
    catalogCurrent = [];
    nameMatches = {};
  });

  it("titles an existing record as an edit and shows its carbs fields", async () => {
    await openWith({
      kind: "carbs",
      data: { id: "c1", mills, carbs: 45, absorptionTime: 180, dataSource: "manual" },
    });

    await expect.element(page.getByText("Edit record")).toBeVisible();
    await expect.element(page.getByText("Edit the details of this record.")).toBeVisible();
    await expect.element(page.getByText("Date & time")).toBeVisible();
    await expect.element(page.getByLabelText("Absorption time (min)")).toHaveValue(180);
    await expect.element(page.getByLabelText("Carb time (min)")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
  });

  it.each([
    ["Asia/Kathmandu", "2026-03-01T14:15", "2026-03-02T00:10", Date.UTC(2026, 2, 1, 18, 25)],
    ["Pacific/Niue", "2026-02-28T21:30", "2026-02-28T23:50", Date.UTC(2026, 2, 1, 10, 50)],
  ])("shows and stores the time on the clock of %s", async (timeZone, shown, typed, stored) => {
    const onSave = vi.fn();
    await renderDialog(RecordZone, {
      component: TreatmentEditDialog as unknown as Component<Record<string, unknown>>,
      given: {
        open: true,
        record: { kind: "carbs", data: { id: "c1", mills, carbs: 45 } },
        onClose: vi.fn(),
        onSave,
      },
      zone: timeZone,
    });

    const input = page.getByLabelText("Date & time");
    await expect.element(input).toHaveValue(shown);
    await expect.element(page.getByText(`Dates and times are in the ${timeZone}`)).toBeVisible();
    await input.fill(typed);
    await page.getByRole("button", { name: "Save changes" }).click();

    expect((onSave.mock.calls[0][0] as EntryRecord).data.mills).toBe(stored);
  });

  it("shows the linked records on the clock that the input uses", async () => {
    const timeZone = "Asia/Kathmandu";
    const bolus: EntryRecord = { kind: "bolus", data: { id: "b1", mills, insulin: 2 } };
    const carbs: EntryRecord = { kind: "carbs", data: { id: "c1", mills, carbs: 45 } };
    await renderDialog(RecordZone, {
      component: TreatmentEditDialog as unknown as Component<Record<string, unknown>>,
      given: {
        open: true,
        record: bolus,
        correlatedRecords: [carbs],
        onClose: vi.fn(),
        onSave: vi.fn(),
      },
      zone: timeZone,
    });

    // The time of the record itself, and of each of the two in the panel.
    const shown = page.getByText(formatDateTimeCompact(mills, timeZone), { exact: true });
    await expect.element(shown.nth(2)).toBeInTheDocument();
    expect(formatDateTimeCompact(mills, timeZone)).not.toBe(formatDateTimeCompact(mills));
  });

  it("stores the time as it was when only another field changed", async () => {
    const onSave = await openWith({ kind: "carbs", data: { id: "c1", mills, carbs: 45 } });

    await page.getByLabelText("Absorption time (min)").fill("120");
    await page.getByRole("button", { name: "Save changes" }).click();

    expect((onSave.mock.calls[0][0] as EntryRecord).data.mills).toBe(mills);
  });

  it("titles a record without an id as an add", async () => {
    await openWith({ kind: "carbs", data: { mills, carbs: 0 } });

    await expect.element(page.getByText("Add record")).toBeVisible();
    await expect.element(page.getByText("Log a new record.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Create record" })).toBeVisible();
  });

  it("saves the edited carbs fields", async () => {
    const onSave = await openWith({ kind: "carbs", data: { id: "c1", mills, carbs: 45 } });

    await page.getByLabelText("Absorption time (min)").fill("120");
    await page.getByRole("button", { name: "Save changes" }).click();

    expect(onSave).toHaveBeenCalledTimes(1);
    const saved = onSave.mock.calls[0][0] as EntryRecord;
    expect(saved.kind).toBe("carbs");
    expect(saved.data).toMatchObject({ id: "c1", carbs: 45, absorptionTime: 120 });
  });

  const fiasp = {
    id: "ins-fiasp",
    name: "Fiasp (Faster Aspart)",
    isCurrent: true,
    role: "Bolus",
    dia: 4,
    peak: 55,
    curve: "RapidActing",
    concentration: 100,
  };
  const humalog = {
    id: "ins-humalog",
    name: "Humalog",
    isCurrent: true,
    role: "Bolus",
    dia: 5,
    peak: 75,
    curve: "RapidActing",
    concentration: 100,
  };

  it("links an unlinked bolus to the insulin chosen in the picker", async () => {
    insulinsCurrent = [fiasp, humalog];
    const onSave = await openWith({
      kind: "bolus",
      data: { id: "b1", mills, insulin: 2, insulinType: "FIASP" },
    });

    await page.getByText("Select insulin...").click();
    await page.getByRole("option", { name: "Fiasp (Faster Aspart)" }).click();
    await page.getByRole("button", { name: "Save changes" }).click();

    const saved = onSave.mock.calls[0][0] as EntryRecord;
    if (saved.kind !== "bolus") throw new Error("expected a bolus");
    expect(saved.data.insulinContext).toMatchObject({
      patientInsulinId: "ins-fiasp",
      insulinName: "Fiasp (Faster Aspart)",
      dia: 4,
    });
    expect(toUpdateEntryInput(saved, saved).data).toMatchObject({
      patientInsulinId: "ins-fiasp",
      insulinType: "Fiasp (Faster Aspart)",
    });
  });

  it("relinks a linked bolus to another insulin", async () => {
    insulinsCurrent = [fiasp, humalog];
    const onSave = await openWith({
      kind: "bolus",
      data: {
        id: "b1",
        mills,
        insulin: 2,
        insulinType: "Fiasp (Faster Aspart)",
        insulinContext: { patientInsulinId: "ins-fiasp", insulinName: "Fiasp (Faster Aspart)" },
      },
    });

    await page.getByText("Fiasp (Faster Aspart)").click();
    await page.getByRole("option", { name: "Humalog" }).click();
    await page.getByRole("button", { name: "Save changes" }).click();

    const saved = onSave.mock.calls[0][0] as EntryRecord;
    expect(toUpdateEntryInput(saved, saved).data).toMatchObject({
      patientInsulinId: "ins-humalog",
    });
  });

  describe("a stored record", () => {
    const save = page.getByRole("button", { name: "Save changes" });

    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "Asia/Kolkata" });
      resetLocalTimeZone();
    });
    afterEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
      resetLocalTimeZone();
    });

    it("of a bolus shows its amounts, and a save changes only what was typed", async () => {
      insulinsCurrent = [fiasp];
      const data = {
        id: "b1",
        mills,
        insulin: 4,
        programmed: 5,
        delivered: 3,
        duration: 90,
        bolusType: BolusType.Square,
        automatic: true,
        insulinType: "Old pen",
        insulinContext: { patientInsulinId: "ins-removed", insulinName: "Old pen", dia: 5 },
        unabsorbed: 0.4,
        dataSource: "glooko",
      };
      const onSave = await openWith({ kind: "bolus", data });
      await expect.element(page.getByLabelText("Insulin (U)")).toHaveValue(4);
      await expect.element(page.getByLabelText("Programmed")).toHaveValue(5);
      await expect.element(page.getByLabelText("Delivered")).toHaveValue(3);
      await expect.element(page.getByLabelText("Duration (min)")).toHaveValue(90);
      await expect.element(page.getByRole("checkbox", { name: "Automatic" })).toBeChecked();

      await page.getByLabelText("Delivered").fill("3.5");
      await save.click();

      expect(onSave).toHaveBeenCalledOnce();
      expect(onSave.mock.calls[0][0]).toMatchObject({
        kind: "bolus",
        data: { ...data, delivered: 3.5 },
      });
    });

    it("of carbs shows its times, and takes a new time in the zone of the browser", async () => {
      const data = { id: "c1", mills, carbs: 45, carbTime: 15, absorptionTime: 180 };
      const onSave = await openWith({ kind: "carbs", data });
      await expect.element(page.getByLabelText("Date & time")).toHaveValue("2026-03-01T14:00");
      await expect.element(page.getByLabelText("Carb time (min)")).toHaveValue(15);

      await page.getByLabelText("Date & time").fill("2026-03-01T08:30");
      await save.click();

      const typed = Date.UTC(2026, 2, 1, 3, 0);
      expect(onSave.mock.calls).toEqual([
        [
          { kind: "carbs", data: { ...data, mills: typed } },
          { kind: "carbs", data },
        ],
      ]);
    });

    it("of a BG check shows its unit, and takes another one", async () => {
      const data = {
        id: "g1",
        mills,
        glucose: 5,
        units: GlucoseUnit.Mmol,
        glucoseType: GlucoseType.Finger,
      };
      const onSave = await openWith({ kind: "bgCheck", data });

      await page.getByText("mmol/L", { exact: true }).click();
      await page.getByRole("option", { name: "mg/dL" }).click();
      await page.getByLabelText("Glucose", { exact: true }).fill("100");
      await save.click();

      expect(onSave.mock.calls).toEqual([
        [
          { kind: "bgCheck", data: { ...data, glucose: 100, units: "MgDl" } },
          { kind: "bgCheck", data },
        ],
      ]);
    });

    it("of a long-acting injection takes other units and the insulin that was chosen", async () => {
      const lantus = { id: "ins-lantus", name: "Lantus", isCurrent: true, role: "Basal" };
      const premix = {
        id: "ins-premix",
        name: "Premix 30",
        isCurrent: true,
        role: "Both",
        dia: 12,
      };
      insulinsCurrent = [lantus, premix];
      const data = {
        id: "i1",
        mills,
        units: 18,
        notes: "Evening",
        insulinContext: { patientInsulinId: "ins-lantus", insulinName: "Lantus" },
      };
      const onSave = await openWith({ kind: "basalInjection", data });
      const units = page.getByLabelText("Units (U)");
      const highDose = page.getByText("Confirm the dose. This dose is higher than typical.");
      const premixNote = page.getByText("Log the basal portion only.");
      await expect.element(units).toHaveValue(18);
      await expect.element(premixNote).not.toBeInTheDocument();

      await page.getByText("Lantus", { exact: true }).click();
      await page.getByRole("option", { name: "Premix 30" }).click();
      await expect.element(premixNote).toBeVisible();
      await units.fill("150");
      await expect.element(highDose).toBeVisible();
      await units.fill("20");
      await expect.element(highDose).not.toBeInTheDocument();
      await save.click();

      expect(onSave.mock.calls).toEqual([
        [
          {
            kind: "basalInjection",
            data: {
              ...data,
              units: 20,
              insulinContext: { patientInsulinId: "ins-premix", insulinName: "Premix 30", dia: 12 },
            },
          },
          { kind: "basalInjection", data },
        ],
      ]);
    });
  });

  it("shows and saves the record opened last: a linked one, then that of another row", async () => {
    const carbs: EntryRecord = { kind: "carbs", data: { id: "c1", mills, carbs: 45 } };
    const onSave = vi.fn();
    const { rerender } = await renderDialog(TreatmentEditDialog, {
      open: true,
      record: { kind: "bolus", data: { id: "b1", mills, insulin: 4 } },
      correlatedRecords: [carbs],
      onClose: vi.fn(),
      onSave,
    });
    const save = page.getByRole("button", { name: "Save changes" });

    await page.getByRole("button", { name: "45g" }).click();
    await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(45);
    await save.click();
    expect(onSave.mock.lastCall).toEqual([
      { kind: "carbs", data: { id: "c1", mills, carbs: 45 } },
      carbs,
    ]);

    const next: EntryRecord = { kind: "note", data: { id: "n1", mills, text: "Walk" } };
    await rerender({ record: next, correlatedRecords: [] });
    await expect.element(page.getByLabelText("Carbs (g)")).not.toBeInTheDocument();
    await save.click();
    expect(onSave.mock.lastCall).toMatchObject([
      { kind: "note", data: { id: "n1", text: "Walk" } },
      next,
    ]);
  });

  describe("a linked insulin that is no longer in use", () => {
    const linkedBolus: EntryRecord = {
      kind: "bolus",
      data: {
        id: "b1",
        mills,
        insulin: 2,
        insulinType: "Fiasp",
        insulinContext: { patientInsulinId: "ins-fiasp", insulinName: "Fiasp at the time" },
      },
    };

    it("shows its name, and can be chosen again after another one", async () => {
      insulinsCurrent = [{ ...fiasp, isCurrent: false }, humalog];
      const onSave = await openWith(linkedBolus);

      await page.getByText("Fiasp (Faster Aspart)").click();
      await page.getByRole("option", { name: "Humalog" }).click();
      await expect.element(page.getByText("Fiasp (Faster Aspart)")).not.toBeInTheDocument();
      await page.getByText("Humalog").click();
      await page.getByRole("option", { name: "Fiasp (Faster Aspart)" }).click();
      await page.getByRole("button", { name: "Save changes" }).click();

      const saved = onSave.mock.calls[0][0] as EntryRecord;
      expect(toUpdateEntryInput(saved, saved).data).toMatchObject({
        patientInsulinId: "ins-fiasp",
      });
    });

    it("shows the name on the record when the insulin is deleted, until another is chosen", async () => {
      insulinsCurrent = [humalog];
      await openWith(linkedBolus);

      await page.getByText("Fiasp at the time").click();
      await page.getByRole("option", { name: "Humalog" }).click();

      await expect.element(page.getByText("Humalog")).toBeVisible();
      await expect.element(page.getByText("Fiasp at the time")).not.toBeInTheDocument();
    });

    it("is not offered for a bolus that is not linked to it", async () => {
      insulinsCurrent = [{ ...fiasp, isCurrent: false }, humalog];
      await openWith({ kind: "bolus", data: { id: "b1", mills, insulin: 2 } });

      await page.getByText("Select insulin...").click();

      await expect.element(page.getByRole("option", { name: "Humalog" })).toBeVisible();
      expect(page.getByRole("option", { name: /Fiasp/ }).elements()).toHaveLength(0);
    });
  });

  it("shows the type of a stored bolus, and lets only a new one take another", async () => {
    const reason = page.getByText("Nocturne cannot save a new type for a stored bolus.");
    const { rerender } = await renderDialog(TreatmentEditDialog, {
      props: {
        open: true,
        record: { kind: "bolus", data: { id: "b1", mills, insulin: 2, bolusType: BolusType.Dual } },
        onClose: vi.fn(),
        onSave: vi.fn(),
      },
    });

    const type = page.getByLabelText("Bolus type");
    await expect.element(type).toHaveTextContent("Dual");
    await expect.element(type).toBeDisabled();
    await expect.element(type).toHaveAccessibleDescription(/cannot save a new type/);
    await expect.element(reason).toBeVisible();

    await rerender({
      record: { kind: "bolus", data: { mills, insulin: 2, bolusType: BolusType.Dual } },
    });
    await expect.element(type).toBeEnabled();
    await expect.element(reason).not.toBeInTheDocument();
  });

  describe("an amount", () => {
    const create = page.getByRole("button", { name: "Create record" });
    const change = page.getByRole("button", { name: "Save changes" });
    const amounts = [
      { kind: "bolus", field: "insulin", label: "Insulin (U)", typed: 2.03 },
      { kind: "carbs", field: "carbs", label: "Carbs (g)", typed: 12.5 },
      { kind: "bgCheck", field: "glucose", label: "Glucose", typed: 5.5 },
      { kind: "basalInjection", field: "units", label: "Units (U)", typed: 18.3 },
    ] as const;

    it.each(amounts)(
      "that nobody typed holds a new $kind, and any typed one is sent",
      async ({ kind, field, label, typed }) => {
        const onSave = await openWith({ kind, data: { mills } } as EntryRecord);
        const amount = page.getByLabelText(label, { exact: true });

        await expect.element(amount).toHaveValue(null);
        await expect
          .element(page.getByRole("alert"))
          .toMatchTextContent("You cannot save it without");
        await expect.element(create).toBeDisabled();
        await amount.fill("0");
        if (kind === "basalInjection") await expect.element(create).toBeDisabled();
        else await expect.element(create).toBeEnabled();
        await amount.fill(String(typed));
        await create.click();

        expect(onSave).toHaveBeenCalledOnce();
        expect(onSave.mock.calls[0][0].data).toMatchObject({ [field]: typed });
      }
    );

    it.each(amounts)(
      "between the steps of its field keeps a stored $kind, and a cleared one holds it",
      async ({ kind, field, label, typed }) => {
        const record = { kind, data: { id: "r1", mills, [field]: typed } } as EntryRecord;
        const onSave = await openWith(record);
        await change.click();
        expect(onSave.mock.calls[0][0].data).toMatchObject({ [field]: typed });

        await page.getByLabelText(label, { exact: true }).fill("");
        await userEvent.keyboard("{Enter}");
        await expect.element(change).toBeDisabled();
        await userEvent.tab();
        await expect.element(page.getByText("This record is stored with an amount.")).toBeVisible();
        expect(onSave).toHaveBeenCalledOnce();
      }
    );

    it("out of range, or with a fraction where the API takes whole minutes, holds the save", async () => {
      await openWith({ kind: "carbs", data: { id: "c1", mills, carbs: 45 } });
      const carbs = page.getByLabelText("Carbs (g)");
      const absorption = page.getByLabelText("Absorption time (min)");

      await carbs.fill("-5");
      await userEvent.tab();
      await expect.element(page.getByText("Enter 0 or more in Carbs (g).")).toBeVisible();
      await expect.element(change).toBeDisabled();
      await carbs.fill("5");
      await absorption.fill("90.5");
      await userEvent.tab();
      await expect
        .element(page.getByText("Enter a whole number in Absorption time (min)."))
        .toBeVisible();
      await expect.element(change).toBeDisabled();
      await absorption.fill("90");
      await expect.element(change).toBeEnabled();
    });

    it("names both limits of a field that has them", async () => {
      await openWith({ kind: "basalInjection", data: { id: "i1", mills, units: 20 } });

      await page.getByLabelText("Units (U)").fill("501");
      await userEvent.tab();
      await expect
        .element(page.getByText("Enter a number from 0 to 500 in Units (U)."))
        .toBeVisible();
    });

    it("that the browser cannot read holds the save, and does not follow to a linked record", async () => {
      const linked: EntryRecord = { kind: "bolus", data: { id: "b2", mills, insulin: 1 } };
      await renderDialog(TreatmentEditDialog, {
        props: {
          open: true,
          record: { kind: "bolus", data: { id: "b1", mills, insulin: 4 } },
          correlatedRecords: [linked],
          onClose: vi.fn(),
          onSave: vi.fn(),
        },
      });
      await page.getByLabelText("Programmed").click();
      // Key by key: a value bound between two keys sent at once would replace the text.
      for (const key of "2e") {
        await userEvent.keyboard(key);
        await tick();
      }
      await userEvent.tab();
      await expect
        .element(page.getByText("Nocturne cannot read the number in Programmed. Enter it again."))
        .toBeVisible();
      await expect.element(change).toBeDisabled();

      await page.getByRole("button", { name: "1.00U" }).click();
      await expect.element(change).toBeEnabled();
    });
  });

  describe("the unit of a BG check", () => {
    afterEach(() => {
      glucoseUnits.current = "mg/dl";
    });

    it.each([
      ["mmol", "mmol/L", GlucoseUnit.Mmol],
      ["mg/dl", "mg/dL", GlucoseUnit.MgDl],
    ] as const)("starts as the person's own, %s", async (own, text, units) => {
      glucoseUnits.current = own;
      const onSave = await openWith({ kind: "bgCheck", data: { mills } });
      await expect.element(page.getByText(text, { exact: true })).toBeVisible();

      await page.getByLabelText("Glucose", { exact: true }).fill("6");
      await page.getByRole("button", { name: "Create record" }).click();

      expect(onSave.mock.calls[0][0].data).toMatchObject({ glucose: 6, units });
    });

    it("is mg/dL for a stored check without one, whatever the person reads", async () => {
      glucoseUnits.current = "mmol";
      const onSave = await openWith({ kind: "bgCheck", data: { id: "g1", mills, glucose: 100 } });
      await expect.element(page.getByText("mg/dL", { exact: true })).toBeVisible();

      await page.getByRole("button", { name: "Save changes" }).click();
      expect(onSave.mock.calls[0][0].data.units).toBeUndefined();
    });
  });

  describe("an insulin used only as basal", () => {
    const lantus = { id: "ins-lantus", name: "Lantus", isCurrent: true, role: "Basal" };
    const premix = { id: "ins-premix", name: "Premix 30", isCurrent: true, role: "Both" };
    const hint = page.getByText("Record a dose of basal insulin", { exact: false });

    it("is not offered for a bolus, which names the long-acting injection instead", async () => {
      insulinsCurrent = [lantus, premix, humalog];
      await openWith({ kind: "bolus", data: { mills } });
      await expect.element(hint).toMatchTextContent(/Long-acting injection/);

      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: "Humalog" })).toBeVisible();
      await expect.element(page.getByRole("option", { name: "Premix 30" })).toBeVisible();
      expect(page.getByRole("option", { name: "Lantus" }).elements()).toHaveLength(0);
    });

    it("stays on a bolus that is stored with it", async () => {
      insulinsCurrent = [lantus, humalog];
      const onSave = await openWith({
        kind: "bolus",
        data: { id: "b1", mills, insulin: 2, insulinContext: { patientInsulinId: "ins-lantus" } },
      });
      await expect.element(page.getByText("Lantus", { exact: true })).toBeVisible();
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(
        toUpdateEntryInput(onSave.mock.calls[0][0], onSave.mock.calls[0][1]).data
      ).toMatchObject({
        patientInsulinId: "ins-lantus",
      });
    });

    it("is not linked to the bolus it was added from", async () => {
      createInsulin.mockResolvedValueOnce(lantus);
      const onSave = await openWith({ kind: "bolus", data: { mills } });
      await page.getByLabelText("Insulin (U)").fill("2");
      await page.getByText("Select insulin...").click();
      await page.getByRole("option", { name: "Add new insulin..." }).click();
      await page.getByText("Select category").click();
      await page
        .getByRole("option", { name: /Long acting/ })
        .first()
        .click();
      await page.getByLabelText("Brand / name").fill("Lantus");
      await page.getByRole("button", { name: "Add insulin" }).click();
      await expect.element(page.getByText("Add new insulin")).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Create record" }).click();

      expect(toCreateEntryInput(onSave.mock.calls[0][0], "UTC").data).not.toMatchObject({
        insulinType: "Lantus",
      });
    });
  });

  it("sends whether a bolus is automatic, and has no box that no request takes", async () => {
    const onSave = await openWith({
      kind: "bolus",
      data: { id: "b1", mills, insulin: 2, automatic: true },
    });
    expect(page.getByRole("checkbox").elements()).toHaveLength(1);

    await page.getByRole("checkbox", { name: "Automatic" }).click();
    await page.getByRole("button", { name: "Save changes" }).click();

    expect(toUpdateEntryInput(onSave.mock.calls[0][0], onSave.mock.calls[0][1]).data).toMatchObject(
      { automatic: false }
    );
  });

  describe("the insulins of a long-acting injection", () => {
    afterEach(() => {
      delete pageState.data.reportTimeZone;
    });
    const former = {
      id: "ins-lantus",
      name: "Lantus",
      role: "Basal",
      isCurrent: false,
      startDate: "2026-03-09",
      endDate: "2026-03-10",
    };

    it.each([
      ["2026-03-10T15:00:00Z", "UTC", true],
      ["2026-03-10T23:59:00Z", "UTC", true],
      ["2026-03-11T00:00:00Z", "UTC", false],
      ["2026-03-11T03:00:00Z", "America/Los_Angeles", true],
      ["2026-03-10T15:00:00Z", "Asia/Tokyo", false],
      ["2026-03-08T16:00:00Z", "Asia/Tokyo", true],
      ["2026-03-08T14:00:00Z", "Asia/Tokyo", false],
    ])("at %s in %s offer one used on 9 and 10 March: %s", async (at, zone, offered) => {
      pageState.data.reportTimeZone = zone;
      insulinsCurrent = [
        former,
        { id: "ins-tresiba", name: "Tresiba", role: "Both", isCurrent: true },
      ];
      await openWith({ kind: "basalInjection", data: { mills: Date.parse(at) } });

      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: "Tresiba" })).toBeVisible();
      expect(page.getByRole("option", { name: "Lantus" }).elements()).toHaveLength(offered ? 1 : 0);
    });

    it.each([
      [-420, true],
      [0, false],
    ])("are those of the day by the offset it is sent with, %s", async (utcOffset, offered) => {
      pageState.data.reportTimeZone = "Asia/Tokyo";
      insulinsCurrent = [
        former,
        { id: "ins-tresiba", name: "Tresiba", role: "Both", isCurrent: true },
      ];
      const at = Date.parse("2026-03-11T03:00:00Z");
      await openWith({ kind: "basalInjection", data: { mills: at, utcOffset } });

      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: "Tresiba" })).toBeVisible();
      expect(page.getByRole("option", { name: "Lantus" }).elements()).toHaveLength(offered ? 1 : 0);
    });

    it("keep showing the chosen one when the time moves to a day it was not in use", async () => {
      insulinsCurrent = [former];
      const onSave = await openWith({
        kind: "basalInjection",
        data: { mills: Date.parse("2026-03-10T12:00:00Z") },
      });
      const reason = page.getByText("This insulin is not one of your basal insulins", {
        exact: false,
      });
      await page.getByText("Select insulin...").click();
      await page.getByRole("option", { name: "Lantus" }).click();
      await expect.element(reason).not.toBeInTheDocument();

      await page.getByLabelText("Date & time").fill("2026-03-20T12:00");
      await userEvent.tab();
      await expect.element(reason).toBeVisible();
      await expect.element(page.getByText("Lantus", { exact: true })).toBeVisible();
      expect(onSave).not.toHaveBeenCalled();
    });

    it("leave out one no longer in use today, and offer it for an earlier day when its last day is not known", async () => {
      insulinsCurrent = [{ ...former, startDate: undefined, endDate: undefined }];
      const { rerender } = await renderDialog(TreatmentEditDialog, {
        props: {
          open: true,
          record: { kind: "basalInjection", data: { mills: Date.now() } },
          onClose: vi.fn(),
          onSave: vi.fn(),
        },
      });
      await page.getByText("Select insulin...").click();
      expect(page.getByRole("option").elements()).toHaveLength(0);
      await userEvent.keyboard("{Escape}");

      await rerender({ record: { kind: "basalInjection", data: { mills } } });
      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: "Lantus" })).toBeVisible();
    });
  });

  it("holds a new dual bolus until its parts are entered, and sends them", async () => {
    const onSave = await openWith({ kind: "bolus", data: { mills, insulin: 5 } });
    const save = page.getByRole("button", { name: "Create record" });

    await expect.element(page.getByLabelText("Given at once (U)")).not.toBeInTheDocument();
    await page.getByLabelText("Bolus type").click();
    await page.getByRole("option", { name: "Dual" }).click();
    await expect.element(page.getByText(/Enter the insulin given at once/)).toBeVisible();
    await expect.element(page.getByText(/Enter the duration/)).toBeVisible();
    await expect.element(save).toBeDisabled();
    await page.getByLabelText("Given at once (U)").fill("2");
    await page.getByLabelText("Duration (min)").fill("120");
    await save.click();

    const saved = onSave.mock.calls[0][0] as EntryRecord;
    expect(toCreateEntryInput(saved, "UTC").data).toMatchObject({
      insulin: 5,
      bolusType: "Dual",
      duration: 120,
      immediateInsulin: 2,
    });
  });

  it("fills in the part given at once of a stored dual bolus", async () => {
    const onSave = await openWith({
      kind: "bolus",
      data: { id: "b1", mills, insulin: 5, bolusType: BolusType.Dual, duration: 60 },
    });

    await page.getByLabelText("Given at once (U)").fill("2");
    await page.getByRole("button", { name: "Save changes" }).click();

    const saved = onSave.mock.calls[0][0] as EntryRecord;
    expect(toUpdateEntryInput(saved, saved).data).toMatchObject({
      duration: 60,
      immediateInsulin: 2,
    });
  });

  it("says no record is selected when given none", async () => {
    await openWith(null);

    await expect.element(page.getByText("No record selected")).toBeVisible();
    await expect
      .element(page.getByText("Select a row in the table to view and edit its details."))
      .toBeVisible();
  });

  it("opens the add-insulin form from a bolus's insulin picker", async () => {
    await openWith({ kind: "bolus", data: { id: "b1", mills, insulin: 2 } });

    await page.getByText("Select insulin...").click();
    await page.getByRole("option", { name: "Add new insulin..." }).click();

    await expect.element(page.getByText("Add new insulin")).toBeVisible();
    await expect.element(page.getByText("Brand / name")).toBeVisible();
    await expect.element(page.getByText("Duration of insulin action")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Add insulin" })).toBeDisabled();
  });

  it("links a bolus to the insulin that was added for it", async () => {
    createInsulin.mockImplementationOnce(() => {
      insulinsCurrent = [humalog];
      void insulinsQuery.refresh();
      return humalog;
    });
    const onSave = await openWith({ kind: "bolus", data: { id: "b1", mills, insulin: 2 } });

    await page.getByText("Select insulin...").click();
    await page.getByRole("option", { name: "Add new insulin..." }).click();
    await page.getByText("Select category").click();
    await page.getByRole("option").first().click();
    await page.getByLabelText("Brand / name").fill("Humalog");
    await page.getByRole("button", { name: "Add insulin" }).click();
    await expect.element(page.getByText("Add new insulin")).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Save changes" }).click();

    expect(onSave.mock.calls[0][0].data).toMatchObject({
      insulinType: "Humalog",
      insulinContext: { patientInsulinId: "ins-humalog", insulinName: "Humalog" },
    });
  });

  it("shows why the server refused the new insulin, and keeps the form", async () => {
    createInsulin.mockRejectedValueOnce({
      status: 400,
      body: { message: "That insulin already exists" },
    });
    await openWith({ kind: "bolus", data: { id: "b1", mills, insulin: 2 } });

    await page.getByText("Select insulin...").click();
    await page.getByRole("option", { name: "Add new insulin..." }).click();
    await page.getByText("Select category").click();
    await page.getByRole("option").first().click();
    await page.getByLabelText("Brand / name").fill("Fiasp");
    await page.getByRole("button", { name: "Add insulin" }).click();

    await expect.element(page.getByRole("alert")).toMatchTextContent("That insulin already exists");
    await expect.element(page.getByLabelText("Brand / name")).toHaveValue("Fiasp");
    await expect.element(page.getByRole("button", { name: "Add insulin" })).toBeEnabled();
  });

  describe("the new insulin's action time", () => {
    async function openAddInsulin() {
      await openWith({ kind: "bolus", data: { id: "b1", mills, insulin: 2 } });
      await page.getByText("Select insulin...").click();
      await page.getByRole("option", { name: "Add new insulin..." }).click();
      await page.getByText("Select category").click();
      await page.getByRole("option").first().click();
    }

    it("saves none when the person leaves the field empty", async () => {
      createInsulin.mockClear();
      await openAddInsulin();

      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
      await page.getByLabelText("Brand / name").fill("Custom insulin");
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      const sent = createInsulin.mock.calls[0][0];
      expect(sent.name).toBe("Custom insulin");
      expect(sent.dia).toBeUndefined();
      expect(sent.peak).toBeUndefined();
      expect(sent.curve).toBeUndefined();
    });

    it("sets the role of the category an accepted catalog match belongs to", async () => {
      const lantus = {
        id: "lantus",
        name: "Lantus (Insulin Glargine)",
        category: "LongActing",
        defaultDia: 24,
        concentration: 100,
      };
      catalogCurrent = [lantus];
      nameMatches = { Lantus: lantus };
      createInsulin.mockClear();
      await openAddInsulin();

      await page.getByLabelText("Brand / name").fill("Lantus");
      await page.getByRole("button", { name: "Use Lantus (Insulin Glargine)" }).click();
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      const sent = createInsulin.mock.calls[0][0];
      expect(sent.formulationId).toBe("lantus");
      expect(sent.role).toBe("Basal");
    });

    it("sends the own-insulin flag for a typed insulin with no formulation", async () => {
      createInsulin.mockClear();
      await openAddInsulin();

      await page.getByLabelText("Brand / name").fill("Custom insulin");
      await expect
        .element(page.getByRole("checkbox", { name: "This is my own insulin, not a catalog one" }))
        .toBeChecked();
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].isOwnInsulin).toBe(true);
    });

    it("starts the concentration empty and sends none for an insulin with no formulation", async () => {
      createInsulin.mockClear();
      await openAddInsulin();

      await expect.element(page.getByLabelText("Concentration")).toHaveValue(null);
      await page.getByLabelText("Brand / name").fill("Custom insulin");
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].concentration).toBeUndefined();
    });

    it("takes the concentration from the formulation", async () => {
      createInsulin.mockClear();
      catalogCurrent = [
        {
          id: "f3",
          name: "Humalog U200",
          category: "RapidActing",
          defaultDia: 4,
          concentration: 200,
        },
      ];
      await openAddInsulin();

      await page.getByText("Select formulation").click();
      await page.getByText("Humalog U200", { exact: true }).click();
      await expect.element(page.getByLabelText("Concentration")).toHaveValue(200);
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].concentration).toBe(200);
    });

    it("saves what the person types", async () => {
      createInsulin.mockClear();
      await openAddInsulin();

      await page.getByLabelText("Brand / name").fill("Custom insulin");
      await page.getByLabelText("Duration of insulin action").fill("5");
      await page.getByRole("button", { name: "Add insulin" }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].dia).toBe(5);
    });

    it("prefills the formulation's own label value, and nothing when it has none", async () => {
      catalogCurrent = [
        {
          id: "f1",
          name: "Humalog",
          category: "RapidActing",
          defaultDia: 3.5,
          concentration: 100,
        },
        {
          id: "f2",
          name: "Premix 30",
          category: "RapidActing",
          concentration: 100,
        },
      ];
      await openAddInsulin();

      await page.getByText("Select formulation").click();
      await page.getByText("Humalog", { exact: true }).click();
      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(3.5);

      await page.getByLabelText("Formulation").click();
      await page.getByText("Premix 30", { exact: true }).click();
      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
    });
  });
});

describe("the time of a record", () => {
  it("keeps the time when the date typed is not one", async () => {
    const onSave = await openWith({ kind: "carbs", data: { id: "c1", mills, carbs: 45 } });

    const time = page.getByLabelText("Date & time");
    await time.fill("12026-03-01T10:00");
    await page.getByRole("button", { name: "Save changes" }).click();

    expect(onSave).toHaveBeenCalledOnce();
    expect(onSave.mock.calls[0][0].data.mills).toBe(mills);
  });
});
