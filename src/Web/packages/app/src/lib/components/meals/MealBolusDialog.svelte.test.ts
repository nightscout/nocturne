import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";

const removeBolus = vi.hoisted(() => vi.fn());
const toastError = vi.hoisted(() => vi.fn());
const createBolus = vi.hoisted(() => vi.fn());
const updateBolus = vi.hoisted(() => vi.fn());

vi.mock("svelte-sonner", () => ({
  toast: { success: vi.fn(), error: toastError },
}));
// Built with the `form` the generated module imports, so a submission meets the schema as the
// generated `create` and `update` do.
vi.mock("#lib/api/generated/bolus.generated.remote.js", async () => {
  const { form } = await import("#lib/api/remote-server.js");
  const { formCoerce } = await import("#lib/api/generated/form-utils.generated.js");
  const { CreateBolusRequestSchema, UpdateBolusRequestSchema } =
    await import("@nocturne/api-client/schemas");
  const { z } = await import("zod");
  return {
    create: form(formCoerce(CreateBolusRequestSchema), createBolus),
    update: form(
      formCoerce(z.object({ id: z.string(), request: UpdateBolusRequestSchema })),
      updateBolus
    ),
    remove: removeBolus,
  };
});
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => []),
}));

import { STORED_ENTRIES, storedValues } from "#lib/components/entries/stored-entry-fixtures.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import Wrapper from "./meal-bolus-dialog-test-wrapper.svelte";

async function mount(
  meal: {
    correlationId?: string;
    carbIntakes?: { mills: number }[];
    boluses?: ({ id: string; mills: number; insulin: number } & Record<string, unknown>)[];
  } = { correlationId: "0192f0e4-0000-7000-8000-000000000001" }
) {
  let store!: RealtimeStore;
  const onSave = vi.fn();
  await render(Wrapper, {
    props: {
      meal: { boluses: [{ id: "b1", mills: Date.now(), insulin: 4 }], ...meal },
      onstore: (s: RealtimeStore) => (store = s),
      onSave,
    },
  });
  return { store, onSave };
}

async function deleteBolus() {
  await page.getByRole("button", { name: "Delete bolus" }).click();
  await page.getByRole("button", { name: "Delete", exact: true }).click();
}

describe("MealBolusDialog", () => {
  beforeEach(() => {
    toastError.mockClear();
    createBolus.mockReset();
    updateBolus.mockReset();
    createBolus.mockResolvedValue({ id: "new" });
    updateBolus.mockResolvedValue({ id: "new" });
  });

  it("tells the realtime store a treatment changed once a delete succeeds", async () => {
    removeBolus.mockResolvedValue(undefined);
    const { store, onSave } = await mount();
    const before = store.treatmentRevision;

    await deleteBolus();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(store.treatmentRevision).toBe(before + 1);
  });

  it("leaves the store alone when the delete fails", async () => {
    removeBolus.mockRejectedValue(new Error("nope"));
    const { store, onSave } = await mount();
    const before = store.treatmentRevision;

    await deleteBolus();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
    expect(store.treatmentRevision).toBe(before);
    expect(onSave).not.toHaveBeenCalled();
  });

  it("tells the realtime store a treatment changed once a save succeeds", async () => {
    const { store, onSave } = await mount();
    const before = store.treatmentRevision;

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(store.treatmentRevision).toBe(before + 1);
  });

  it("leaves the store alone when the save fails", async () => {
    createBolus.mockResolvedValueOnce(undefined);
    const { store } = await mount();
    const before = store.treatmentRevision;

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
    expect(createBolus).toHaveBeenCalledOnce();
    expect(store.treatmentRevision).toBe(before);
  });

  it("leaves the saving state and says why when the server refuses the save", async () => {
    createBolus.mockRejectedValueOnce({ status: 400, body: { message: "Insulin is too high" } });
    const { store, onSave } = await mount();
    const before = store.treatmentRevision;

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalledWith("Insulin is too high"));
    await expect.element(page.getByRole("button", { name: "Save" })).toBeEnabled();
    expect(store.treatmentRevision).toBe(before);
    expect(onSave).not.toHaveBeenCalled();
  });

  it("posts a new bolus as the create schema takes it", async () => {
    await mount({ correlationId: "0192f0e4-0000-7000-8000-000000000001" });

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(createBolus).toHaveBeenCalledOnce());
    const body = createBolus.mock.calls[0][0];
    expect(body).toMatchObject({
      insulin: 2.03,
      kind: "Manual",
      correlationId: "0192f0e4-0000-7000-8000-000000000001",
    });
    expect(body).not.toHaveProperty("mills");
  });

  it("sends a new bolus as it was typed, at the time of the meal", async () => {
    await mount({
      correlationId: "0192f0e4-0000-7000-8000-000000000001",
      carbIntakes: [{ mills: Date.UTC(2026, 2, 1, 8, 30) }],
    });

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("4");
    await page.getByText("Select...").click();
    await page.getByRole("option", { name: "Square" }).click();
    await page.getByLabelText("Programmed").fill("4.5");
    await page.getByLabelText("Delivered").fill("3.5");
    await page.getByLabelText("Duration (min)").fill("30");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(createBolus).toHaveBeenCalledOnce());
    expect(createBolus.mock.calls[0][0]).toEqual({
      recordId: expect.any(String),
      isRepeat: false,
      timestamp: "2026-03-01T08:30:00.000Z",
      kind: "Manual",
      correlationId: "0192f0e4-0000-7000-8000-000000000001",
      insulin: 4,
      bolusType: "Square",
      programmed: 4.5,
      delivered: 3.5,
      duration: 30,
      automatic: false,
    });
  });

  it("lists the insulin given with each bolus, and deletes the one that was chosen", async () => {
    removeBolus.mockReset();
    const mills = Date.UTC(2026, 2, 1, 8, 30);
    const { onSave } = await mount({
      boluses: [
        { id: "b1", mills, insulin: 4, programmed: 4.5 },
        { id: "b2", mills, insulin: 2, programmed: 2.5 },
      ],
    });
    await expect.element(page.getByText("4.00U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("2.00U", { exact: true })).toBeVisible();

    await page.getByRole("button", { name: "Delete bolus" }).nth(1).click();
    await expect.element(page.getByText("2.00U", { exact: true })).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Delete", exact: true }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(removeBolus.mock.calls).toEqual([["b2"]]);
  });

  it("saves again under the same id after a lost answer, and the next bolus under its own", async () => {
    createBolus.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await mount();
    const save = page.getByRole("button", { name: "Save" });

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await save.click();
    await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
    await expect.element(save).toBeEnabled();
    await save.click();
    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.03");
    await save.click();

    await vi.waitFor(() => expect(createBolus).toHaveBeenCalledTimes(3));
    const [lost, again, next] = createBolus.mock.calls.map(([body]) => body.recordId);
    expect(lost).toMatch(/^[0-9a-f-]{36}$/);
    expect(again).toBe(lost);
    expect(next).not.toBe(lost);
    expect(createBolus.mock.calls.map(([body]) => body.isRepeat)).toEqual([false, true, false]);
  });

  it("posts an edited bolus under request, as the update schema takes it", async () => {
    await mount();

    await page.getByRole("button", { name: "Edit bolus" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    expect(updateBolus.mock.calls[0][0]).toMatchObject({ id: "b1", request: { insulin: 4 } });
  });

  it("keeps the optional fields an edited bolus already holds", async () => {
    const patientInsulinId = "0192f0e4-0000-7000-8000-000000000002";
    await mount({
      boluses: [
        {
          id: "b1",
          mills: Date.UTC(2026, 2, 1, 8, 30),
          insulin: 4,
          automatic: true,
          programmed: 4.5,
          delivered: 3.5,
          duration: 30,
          insulinType: "Fiasp",
          insulinContext: { patientInsulinId },
        },
      ],
    });

    await page.getByRole("button", { name: "Edit bolus" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    expect(updateBolus.mock.calls[0][0]).toMatchObject({
      request: {
        timestamp: "2026-03-01T08:30:00.000Z",
        insulin: 4,
        automatic: true,
        programmed: 4.5,
        delivered: 3.5,
        duration: 30,
        insulinType: "Fiasp",
        patientInsulinId,
      },
    });
  });

  it("posts every field of the stored bolus that the update request takes", async () => {
    mount({ boluses: [STORED_ENTRIES.bolus.record.data] });

    await page.getByRole("button", { name: "Edit bolus" }).click();
    await expect
      .element(page.getByText("Nocturne cannot save a new type for a stored bolus."))
      .toBeVisible();
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    expect(updateBolus.mock.calls[0][0].request).toEqual(storedValues("bolus"));
  });

  const save = page.getByRole("button", { name: "Save" });
  const insulin = page.getByLabelText("Insulin (U)");
  const programmed = page.getByLabelText("Programmed");

  it("saves no new bolus without its insulin, and takes a typed 0", async () => {
    await mount();
    await page.getByRole("button", { name: "Add bolus" }).click();

    await expect.element(page.getByText("Enter the insulin for this bolus.")).toBeVisible();
    await expect.element(save).toBeDisabled();
    await insulin.fill("0");
    await save.click();

    await vi.waitFor(() => expect(createBolus).toHaveBeenCalledOnce());
    expect(createBolus.mock.calls[0][0]).toMatchObject({ insulin: 0 });
  });

  it("holds a stored bolus whose insulin was cleared, or whose numbers cannot be saved", async () => {
    await mount();
    await page.getByRole("button", { name: "Edit bolus" }).click();
    await expect.element(save).toBeEnabled();

    await insulin.fill("");
    await expect.element(save).toBeDisabled();
    await programmed.click();
    await expect
      .element(
        page.getByText("This record is stored with an amount. You cannot save it without one.")
      )
      .toBeVisible();
    await insulin.fill("-1");
    await programmed.click();
    await expect.element(page.getByText("Enter 0 or more in Insulin (U).")).toBeVisible();
    await expect.element(save).toBeDisabled();
    await insulin.fill("4");
    await expect.element(save).toBeEnabled();
    expect(updateBolus).not.toHaveBeenCalled();
  });

  it("saves an automatic bolus as manual once its box is cleared", async () => {
    await mount({ boluses: [{ id: "b1", mills: Date.now(), insulin: 4, automatic: true }] });
    await page.getByRole("button", { name: "Edit bolus" }).click();
    await page.getByRole("checkbox", { name: "Automatic" }).click();
    await save.click();

    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    expect(updateBolus.mock.calls[0][0]).toMatchObject({ request: { automatic: false } });
  });

  it("offers no box that no request takes", async () => {
    await mount();
    await page.getByRole("button", { name: "Edit bolus" }).click();

    await expect.element(page.getByRole("checkbox", { name: "Automatic" })).toBeVisible();
    expect(page.getByRole("checkbox").elements()).toHaveLength(1);
  });

  it("holds a new dual bolus until its parts are entered, and sends them", async () => {
    await mount();
    const save = page.getByRole("button", { name: "Save" });

    await page.getByRole("button", { name: "Add bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("5");
    await page.getByLabelText("Bolus type").click();
    await page.getByRole("option", { name: "Dual" }).click();
    await page.getByLabelText("Duration (min)").fill("120");
    await userEvent.tab();
    await expect.element(page.getByText(/Enter the insulin given at once/)).toBeVisible();
    await expect.element(save).toBeDisabled();
    await page.getByLabelText("Given at once (U)").fill("2");
    await save.click();

    await vi.waitFor(() => expect(createBolus).toHaveBeenCalledOnce());
    expect(createBolus.mock.calls[0][0]).toMatchObject({
      insulin: 5,
      bolusType: "Dual",
      duration: 120,
      immediateInsulin: 2,
    });
  });

  it("takes the part given at once for a stored dual bolus that lacks it", async () => {
    await mount({
      boluses: [{ id: "b1", mills: Date.now(), insulin: 4, bolusType: "Dual", duration: 60 }],
    });

    await page.getByRole("button", { name: "Edit bolus" }).click();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeEnabled();
    await page.getByLabelText("Given at once (U)").fill("1");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    expect(updateBolus.mock.calls[0][0]).toMatchObject({ request: { immediateInsulin: 1 } });
  });

  it("does not offer a bolus on a meal with no correlation id", async () => {
    await mount({ boluses: [] });

    await expect.element(page.getByText("No insulin records for this meal")).toBeVisible();
    await expect
      .element(page.getByText("You cannot add insulin here.", { exact: false }))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Add bolus" })).not.toBeInTheDocument();
  });
});
