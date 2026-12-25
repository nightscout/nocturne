import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { remoteForm, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";

const { createInsulin } = vi.hoisted(() => ({ createInsulin: vi.fn() }));

let insulinsCurrent: unknown[] = [];
let catalogCurrent: unknown[] = [];
let nameMatches: Record<string, unknown> = {};

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => insulinsCurrent),
  createInsulin: remoteForm((data: unknown) => createInsulin(data)),
}));

vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => catalogCurrent),
  getNameMatch: (params: { name: string }) =>
    remoteQuery(() => ({ formulation: nameMatches[params.name] })),
}));

import TreatmentEditDialog from "./TreatmentEditDialog.svelte";
import { BolusType } from "#lib/api/index.js";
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
    expect(toUpdateEntryInput(saved).data).toMatchObject({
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
    expect(toUpdateEntryInput(saved).data).toMatchObject({ patientInsulinId: "ins-humalog" });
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
      expect(toUpdateEntryInput(saved).data).toMatchObject({ patientInsulinId: "ins-fiasp" });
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
    expect(toCreateEntryInput(saved).data).toMatchObject({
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
    expect(toUpdateEntryInput(saved).data).toMatchObject({ duration: 60, immediateInsulin: 2 });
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
