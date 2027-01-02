import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";

const removeBolus = vi.hoisted(() => vi.fn());
const toastError = vi.hoisted(() => vi.fn());
const toastSuccess = vi.hoisted(() => vi.fn());
const bulkRestore = vi.hoisted(() => vi.fn(async (_ids: string[]) => ({})));
type ToastOptions = { action: { onClick: () => Promise<void> } };
const toastSaid = vi.hoisted(() => vi.fn((_message: string, _options: ToastOptions) => {}));
const createBolus = vi.hoisted(() => vi.fn());
const updateBolus = vi.hoisted(() => vi.fn());
let insulinsCurrent: unknown[] = [];

vi.mock("svelte-sonner", () => ({
  toast: Object.assign(toastSaid, { success: toastSuccess, error: toastError }),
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
    bulkRestore,
  };
});
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => insulinsCurrent),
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
  const { rerender, unmount } = await render(Wrapper, {
    props: {
      meal: { boluses: [{ id: "b1", mills: Date.now(), insulin: 4 }], ...meal },
      onstore: (s: RealtimeStore) => (store = s),
      onSave,
    },
  });
  return { store, onSave, rerender, unmount };
}

async function deleteBolus() {
  await page.getByRole("button", { name: "Delete bolus" }).click();
  await page.getByRole("button", { name: "Delete", exact: true }).click();
}

describe("MealBolusDialog", () => {
  beforeEach(() => {
    insulinsCurrent = [];
    toastError.mockClear();
    toastSaid.mockClear();
    bulkRestore.mockClear();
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

  it("offers the Undo of what it deleted once it is closed", async () => {
    removeBolus.mockResolvedValue(undefined);
    const { store, onSave } = await mount();

    await deleteBolus();
    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(toastSaid).not.toHaveBeenCalled();
    await page.getByRole("button", { name: "Close" }).click();

    await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledOnce());
    const [message, { action }] = toastSaid.mock.calls[0];
    expect(message).toBe("Deleted 4 U");
    const before = store.treatmentRevision;
    await action.onClick();
    expect(bulkRestore.mock.calls).toEqual([[["b1"]]]);
    expect(store.treatmentRevision).toBe(before + 1);
  });

  it("offers the Undo when the person leaves the page while it is open", async () => {
    removeBolus.mockResolvedValue(undefined);
    const { onSave, unmount } = await mount();

    await deleteBolus();
    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    await unmount();

    expect(toastSaid.mock.calls[0]?.[0]).toBe("Deleted 4 U");
  });

  it("offers the Undo of a delete that ends after the person left the page", async () => {
    let finish!: () => void;
    removeBolus.mockReturnValueOnce(new Promise<void>((resolve) => (finish = resolve)));
    const { onSave, unmount } = await mount();

    await deleteBolus();
    await unmount();
    finish();

    await vi.waitFor(() => expect(toastSaid.mock.calls[0]?.[0]).toBe("Deleted 4 U"));
    expect(onSave).not.toHaveBeenCalled();
  });

  it("refreshes the meals once it is closed when the answer to a delete was lost", async () => {
    removeBolus.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    const { store, onSave } = await mount();
    const before = store.treatmentRevision;

    await deleteBolus();
    await vi.waitFor(() =>
      expect(toastError).toHaveBeenCalledWith(
        "Nocturne could not confirm that it deleted 4 U. Try again."
      )
    );
    expect(onSave).not.toHaveBeenCalled();
    await page.getByRole("button", { name: "Close" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalledOnce());
    expect(store.treatmentRevision).toBe(before + 1);
  });

  it("says that a bolus another device deleted is not stored", async () => {
    removeBolus.mockRejectedValueOnce({ status: 404 });
    const { onSave } = await mount();

    await deleteBolus();

    await vi.waitFor(() => expect(toastSuccess).toHaveBeenCalledWith("This entry is not stored."));
    expect(onSave).toHaveBeenCalledOnce();
  });

  it("offers an Undo once, however often it is opened again", async () => {
    removeBolus.mockResolvedValue(undefined);
    const { onSave, rerender } = await mount();
    const close = page.getByRole("button", { name: "Close" });

    await deleteBolus();
    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    await close.click();
    await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledOnce());
    await rerender({ open: false });
    await rerender({ open: true });
    await close.click();

    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    expect(toastSaid).toHaveBeenCalledOnce();
  });

  it("offers the Undo of a delete that ends after the dialog is closed", async () => {
    let finish!: () => void;
    removeBolus.mockReturnValueOnce(new Promise<void>((resolve) => (finish = resolve)));
    await mount();

    await deleteBolus();
    await page.getByRole("button", { name: "Close" }).click();
    expect(toastSaid).not.toHaveBeenCalled();
    finish();

    await vi.waitFor(() => expect(toastSaid.mock.calls[0]?.[0]).toBe("Deleted 4 U"));
  });

  it("offers no Undo when it is closed after a failed delete", async () => {
    removeBolus.mockRejectedValueOnce({ status: 403 });
    await mount();

    await deleteBolus();
    await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
    await page.getByRole("button", { name: "Close" }).click();

    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    expect(toastSaid).not.toHaveBeenCalled();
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

  it("sends the UTC offset at the time of the meal", async () => {
    await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/Los_Angeles" });
    try {
      const mills = Date.UTC(2025, 6, 11, 4);
      await mount({
        correlationId: "0192f0e4-0000-7000-8000-000000000001",
        carbIntakes: [{ mills }],
      });

      await page.getByRole("button", { name: "Add bolus" }).click();
      await page.getByLabelText("Insulin (U)").fill("2");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(createBolus).toHaveBeenCalledOnce());
      expect(createBolus.mock.calls[0][0]).toMatchObject({
        timestamp: new Date(mills).toISOString(),
        utcOffset: -420,
      });
    } finally {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    }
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
      utcOffset: expect.any(Number),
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

  it("tells the server which fields to keep, but not one it was sent another value of", async () => {
    updateBolus.mockRejectedValueOnce({ status: 500 });
    mount({ boluses: [STORED_ENTRIES.bolus.record.data] });

    await page.getByRole("button", { name: "Edit bolus" }).click();
    await page.getByLabelText("Insulin (U)").fill("2.6");
    await page.getByRole("button", { name: "Save" }).click();
    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledOnce());
    await page.getByLabelText("Insulin (U)").fill("2.5");
    await page.getByRole("button", { name: "Save" }).click();
    await vi.waitFor(() => expect(updateBolus).toHaveBeenCalledTimes(2));

    for (const [{ request }] of updateBolus.mock.calls) {
      expect(request.unchanged).toEqual(expect.arrayContaining(["timestamp", "programmed"]));
      expect(request.unchanged).not.toContain("insulin");
    }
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
    const stored = storedValues("bolus");
    expect(updateBolus.mock.calls[0][0].request).toEqual({
      ...stored,
      unchanged: expect.arrayContaining(Object.keys(stored)),
    });
  });

  it.each([
    ["no longer in use", [{ id: "ins-1", name: "Fiasp", isCurrent: false }], "Fiasp"],
    ["deleted", [], "Fiasp at the time"],
  ])("names the insulin of a stored bolus when it is %s", async (_, insulins, name) => {
    insulinsCurrent = insulins;
    await mount({
      boluses: [
        {
          id: "b1",
          mills: Date.now(),
          insulin: 4,
          insulinContext: { patientInsulinId: "ins-1", insulinName: "Fiasp at the time" },
        },
      ],
    });

    await page.getByRole("button", { name: "Edit bolus" }).click();

    await expect.element(page.getByText(name, { exact: true })).toBeVisible();
    await expect.element(page.getByText("Select insulin...")).not.toBeInTheDocument();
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
