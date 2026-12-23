import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { DeviceEventType } from "#lib/api/index.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";

const toastError = vi.hoisted(() => vi.fn());
vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: toastError } }));

// What each form's handler received once its schema accepted the post, keyed by record kind and
// `create` or `update`.
const handlers = vi.hoisted(() => {
  const names = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
  return Object.fromEntries(
    names.flatMap((name) => [
      [`${name}.create`, vi.fn(async (_request: unknown) => ({ id: "saved" }))],
      [`${name}.update`, vi.fn(async (_request: unknown) => ({ id: "saved" }))],
    ])
  );
});

// Built with the `form` the generated module imports, so a submission meets the schema as the
// generated `create` and `update` forms do.
async function kit() {
  const { form } = await import("#lib/api/remote-server.js");
  const { formCoerce } = await import("#lib/api/generated/form-utils.generated.js");
  const { z } = await import("zod");
  const schemas = await import("@nocturne/api-client/schemas");
  return { form, formCoerce, z, schemas };
}

vi.mock("#lib/api/generated/bolus.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(formCoerce(schemas.CreateBolusRequestSchema), handlers["bolus.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpdateBolusRequestSchema })),
      handlers["bolus.update"]
    ),
  };
});
vi.mock("#lib/api/generated/carbIntakes.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(formCoerce(schemas.CreateCarbIntakeRequestSchema), handlers["carbs.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpdateCarbIntakeRequestSchema })),
      handlers["carbs.update"]
    ),
  };
});
vi.mock("#lib/api/generated/bgChecks.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(formCoerce(schemas.UpsertBGCheckRequestSchema), handlers["bgCheck.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpsertBGCheckRequestSchema })),
      handlers["bgCheck.update"]
    ),
  };
});
vi.mock("#lib/api/generated/notes.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(formCoerce(schemas.UpsertNoteRequestSchema), handlers["note.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpsertNoteRequestSchema })),
      handlers["note.update"]
    ),
  };
});
vi.mock("#lib/api/generated/deviceEvents.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(
      formCoerce(schemas.UpsertDeviceEventRequestSchema),
      handlers["deviceEvent.create"]
    ),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpsertDeviceEventRequestSchema })),
      handlers["deviceEvent.update"]
    ),
  };
});
vi.mock("#lib/api/generated/basalInjections.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas } = await kit();
  return {
    ...(await importOriginal<object>()),
    create: form(
      formCoerce(schemas.CreateBasalInjectionRequestSchema),
      handlers["basalInjection.create"]
    ),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpdateBasalInjectionRequestSchema })),
      handlers["basalInjection.update"]
    ),
  };
});
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getInsulins: () => remoteQuery(() => []) };
});

vi.mock("./can-log-events", () => ({ canWriteEntryKind: () => true }));

// Closing the dialog steps browser history back, which in the test runner leaves the test page.
vi.mock("#lib/hooks/dialog-history.svelte.js", () => ({ useDialogHistory: () => {} }));

import EntryEditDialog from "./EntryEditDialog.svelte";

const at = Date.UTC(2026, 9, 27, 7, 30);
const id = (n: number) => `0192f0e4-0000-7000-8000-00000000000${n}`;

describe("EntryEditDialog saves", () => {
  beforeEach(() => {
    for (const handler of Object.values(handlers)) handler.mockClear();
    toastError.mockClear();
  });

  it("creates a meal bolus as the create schemas take it", async () => {
    await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

    await page.getByRole("button", { name: "Save", exact: true }).click();

    await vi.waitFor(() => {
      expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      expect(handlers["carbs.create"]).toHaveBeenCalledOnce();
    });
    expect(handlers["bolus.create"].mock.calls[0][0]).not.toHaveProperty("mills");
  });

  it("starts a new entry at the time it is given", async () => {
    await render(EntryEditDialog, { open: true, entry: null, initialMills: at, onClose: () => {} });

    await page.getByRole("button", { name: "Save", exact: true }).click();

    await vi.waitFor(() => expect(handlers["bolus.create"]).toHaveBeenCalledOnce());
    expect(handlers["bolus.create"].mock.calls[0][0]).toMatchObject({
      timestamp: new Date(at).toISOString(),
    });
  });

  it("stops saving and stays open when the server refuses a record", async () => {
    handlers["bolus.create"].mockRejectedValueOnce({
      status: 400,
      body: { message: "Insulin is too high" },
    });
    const onClose = vi.fn();
    await render(EntryEditDialog, { open: true, entry: null, onClose });

    await page.getByRole("button", { name: "Save", exact: true }).click();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalledWith("Insulin is too high"));
    await expect.element(page.getByRole("button", { name: "Save", exact: true })).toBeEnabled();
    expect(onClose).not.toHaveBeenCalled();
  });

  describe("a save whose answer was lost", () => {
    const kinds = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
    const added = ["BG checks", "Notes", "Device events", "Long-acting injection"];
    const save = () => page.getByRole("button", { name: "Save", exact: true });
    const sentIds = (kind: string) =>
      handlers[`${kind}.create`].mock.calls.map(
        ([body]) => (body as { recordId: string }).recordId
      );

    const repeats = (kind: string) =>
      handlers[`${kind}.create`].mock.calls.map(
        ([body]) => (body as { isRepeat: boolean }).isRepeat
      );

    async function fillEverySection() {
      for (const name of added) {
        await page.getByRole("button", { name: "Add section" }).click();
        await page.getByRole("menuitem", { name }).click();
      }
      await page.getByLabelText("Insulin (U)").fill("2");
      await page.getByLabelText("Carbs (g)").fill("30");
      await page.getByLabelText("Glucose").fill("120");
      await page.getByLabelText("Units (U)").fill("10");
    }

    it("is repeated under the same id for each kind of section, and the next entry has new ids", async () => {
      for (const kind of kinds)
        handlers[`${kind}.create`].mockRejectedValueOnce(new TypeError("Failed to fetch"));
      const props = { open: true, entry: null, onClose: () => {} };
      const { rerender } = await render(EntryEditDialog, props);
      await fillEverySection();

      await save().click();
      await vi.waitFor(() => {
        for (const kind of kinds) expect(sentIds(kind), kind).toHaveLength(1);
        expect(toastError).toHaveBeenCalled();
      });
      await expect.element(save()).toBeEnabled();
      await save().click();
      await vi.waitFor(() => {
        for (const kind of kinds) expect(sentIds(kind), kind).toHaveLength(2);
      });

      const first = kinds.map((kind) => sentIds(kind)[0]);
      expect(kinds.map((kind) => sentIds(kind)[1])).toEqual(first);
      for (const kind of kinds) expect(repeats(kind), kind).toEqual([false, true]);
      expect(new Set(first).size).toBe(kinds.length);
      for (const sent of first) expect(sent).toMatch(/^[0-9a-f-]{36}$/);

      await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
      await rerender({ open: false });
      await rerender({ open: true });
      await page.getByLabelText("Insulin (U)").fill("3");
      await page.getByLabelText("Carbs (g)").fill("20");
      await save().click();
      await vi.waitFor(() => expect(sentIds("carbs")).toHaveLength(3));
      expect(sentIds("bolus")[2]).not.toBe(first[0]);
      expect(sentIds("carbs")[2]).not.toBe(first[1]);
      expect(repeats("carbs")[2]).toBe(false);
    });

    it("keeps the id of a section that is removed and added again", async () => {
      handlers["carbs.create"].mockRejectedValueOnce(new TypeError("Failed to fetch"));
      handlers["bolus.create"].mockRejectedValueOnce(new TypeError("Failed to fetch"));
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      const amount = page.getByLabelText("Carbs (g)");
      await page.getByLabelText("Insulin (U)").fill("2");
      await amount.fill("30");
      await save().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
      await expect.element(save()).toBeEnabled();

      const [, removeCarbs] = document.querySelectorAll("button svg.lucide-x");
      removeCarbs.closest("button")!.click();
      await expect.element(amount).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Add section" }).click();
      await page.getByRole("menuitem", { name: "Carbs" }).click();
      await amount.fill("30");
      await save().click();

      await vi.waitFor(() => expect(sentIds("carbs")).toHaveLength(2));
      expect(sentIds("carbs")[1]).toBe(sentIds("carbs")[0]);
    });
  });

  it("gives a section added to another entry an id of its own", async () => {
    const note = (n: number): EntryRecord => ({ kind: "note", data: { id: id(n), mills: at } });
    handlers["carbs.create"].mockRejectedValue(new TypeError("Failed to fetch"));
    const addCarbs = async (times: number) => {
      await page.getByRole("button", { name: "Add section" }).click();
      await page.getByRole("menuitem", { name: "Carbs" }).click();
      await page.getByLabelText("Carbs (g)").fill("30");
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(times));
    };
    const props = { open: true, entry: note(1), onClose: () => {} };
    const { rerender } = await render(EntryEditDialog, props);
    await addCarbs(1);

    await rerender({ entry: note(2) });
    await expect.element(page.getByLabelText("Carbs (g)")).not.toBeInTheDocument();
    await addCarbs(2);

    const sent = handlers["carbs.create"].mock.calls.map(
      ([body]) => (body as { recordId: string }).recordId
    );
    handlers["carbs.create"].mockResolvedValue({ id: "saved" });
    expect(sent).toHaveLength(2);
    expect(sent[1]).not.toBe(sent[0]);
  });

  describe("a stored entry whose records have different times", () => {
    const later = at + 15 * 60_000;
    const kinds = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
    const stored: EntryRecord[] = [
      { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } },
      { kind: "carbs", data: { id: id(2), mills: later, carbs: 30 } },
      { kind: "bgCheck", data: { id: id(3), mills: later, glucose: 120 } },
      { kind: "note", data: { id: id(4), mills: later, text: "Lunch" } },
      { kind: "deviceEvent", data: { id: id(5), mills: later } },
      { kind: "basalInjection", data: { id: id(6), mills: later, units: 10 } },
    ];
    const savedTimes = async (saved: string[]) => {
      await vi.waitFor(() => {
        for (const kind of saved) expect(handlers[`${kind}.update`], kind).toHaveBeenCalledOnce();
      });
      return saved.map((kind) => {
        const { request } = handlers[`${kind}.update`].mock.calls[0][0] as {
          request: { timestamp: string | Date };
        };
        return new Date(request.timestamp).getTime();
      });
    };

    it("leaves each record at its own time", async () => {
      const [entry, ...correlatedRecords] = stored;
      await render(EntryEditDialog, { open: true, entry, correlatedRecords, onClose: () => {} });

      await page.getByRole("button", { name: "Save changes" }).click();

      expect(await savedTimes(kinds)).toEqual([at, later, later, later, later, later]);
    });

    it("leaves a record at its own time when its section is removed and added again", async () => {
      const [entry, carbs] = stored;
      await render(EntryEditDialog, {
        open: true,
        entry,
        correlatedRecords: [carbs],
        onClose: () => {},
      });

      const amount = page.getByLabelText("Carbs (g)");
      let section = amount.element().parentElement;
      while (section && !section.querySelector("button svg.lucide-x"))
        section = section.parentElement;
      section!.querySelector("button svg.lucide-x")!.closest("button")!.click();
      await expect.element(amount).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Add section" }).click();
      await page.getByRole("menuitem", { name: "Carbs" }).click();
      await expect.element(amount).toBeInTheDocument();
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(await savedTimes(["bolus", "carbs"])).toEqual([at, later]);
    });

    it("keeps the distance between them when the time is changed", async () => {
      const [bolus, carbs] = stored;
      await render(EntryEditDialog, {
        open: true,
        entry: carbs,
        correlatedRecords: [bolus],
        onClose: () => {},
      });

      const time = page.getByLabelText("Date & time");
      const shown = (time.element() as HTMLInputElement).value;
      const [day, clock] = shown.split("T");
      const [hour, minute] = clock.split(":").map(Number);
      const minutes = String(minute + 10).padStart(2, "0");
      await time.fill(`${day}T${String(hour).padStart(2, "0")}:${minutes}`);
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(await savedTimes(["bolus", "carbs"])).toEqual([at + 600_000, later + 600_000]);
    });
  });

  it("saves each kind of record under request, as its update schema takes it", async () => {
    const entry: EntryRecord = { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } };
    const correlatedRecords: EntryRecord[] = [
      { kind: "carbs", data: { id: id(2), mills: at, carbs: 30 } },
      { kind: "bgCheck", data: { id: id(3), mills: at, glucose: 120 } },
      { kind: "note", data: { id: id(4), mills: at, text: "Lunch" } },
      { kind: "deviceEvent", data: { id: id(5), mills: at } },
      { kind: "basalInjection", data: { id: id(6), mills: at, units: 10 } },
    ];
    await render(EntryEditDialog, { open: true, entry, correlatedRecords, onClose: () => {} });

    await page.getByRole("button", { name: "Save changes" }).click();

    const kinds = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
    await vi.waitFor(() => {
      for (const kind of kinds) expect(handlers[`${kind}.update`], kind).toHaveBeenCalledOnce();
    });

    expect(handlers["bolus.update"].mock.calls[0][0]).toMatchObject({
      id: id(1),
      request: { insulin: 2, timestamp: new Date(at).toISOString() },
    });
  });

  it("keeps the optional fields a record already holds", async () => {
    const entry: EntryRecord = {
      kind: "bolus",
      data: {
        id: id(1),
        mills: at,
        insulin: 2,
        duration: 30,
        programmed: 2.5,
        delivered: 2,
        insulinType: "Fiasp",
        unabsorbed: 0.5,
      },
    };
    const correlatedRecords: EntryRecord[] = [
      {
        kind: "carbs",
        data: { id: id(2), mills: at, carbs: 30, carbTime: 15, absorptionTime: 180 },
      },
      { kind: "deviceEvent", data: { id: id(5), mills: at, notes: "New site" } },
      {
        kind: "basalInjection",
        data: {
          id: id(6),
          mills: at,
          units: 10,
          notes: "Evening",
          insulinContext: { patientInsulinId: id(7) },
        },
      },
    ];
    await render(EntryEditDialog, { open: true, entry, correlatedRecords, onClose: () => {} });

    await page.getByRole("button", { name: "Save changes" }).click();

    const kinds = ["bolus", "carbs", "deviceEvent", "basalInjection"];
    await vi.waitFor(() => {
      for (const kind of kinds) expect(handlers[`${kind}.update`], kind).toHaveBeenCalledOnce();
    });

    const received = (kind: string) => handlers[`${kind}.update`].mock.calls[0][0];
    expect(received("bolus")).toMatchObject({
      request: {
        duration: 30,
        programmed: 2.5,
        delivered: 2,
        insulinType: "Fiasp",
        unabsorbed: 0.5,
      },
    });
    expect(received("carbs")).toMatchObject({ request: { carbTime: 15, absorptionTime: 180 } });
    expect(received("deviceEvent")).toMatchObject({ request: { notes: "New site" } });
    expect(received("basalInjection")).toMatchObject({
      request: { notes: "Evening", patientInsulinId: id(7) },
    });
  });

  it("saves the other records and leaves a device event of an unknown type as stored", async () => {
    const entry: EntryRecord = { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } };
    const correlatedRecords: EntryRecord[] = [
      { kind: "deviceEvent", data: { id: id(5), mills: at, eventType: DeviceEventType.Unknown } },
    ];
    const onClose = vi.fn();
    await render(EntryEditDialog, { open: true, entry, correlatedRecords, onClose });

    const save = page.getByRole("button", { name: "Save changes" });
    await expect.element(save).toBeEnabled();
    await save.click();

    await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(handlers["bolus.update"]).toHaveBeenCalledOnce();
    expect(handlers["deviceEvent.update"]).not.toHaveBeenCalled();
    expect(handlers["deviceEvent.create"]).not.toHaveBeenCalled();
  });

  it("has nothing to save when the only record is a device event of an unknown type", async () => {
    const entry: EntryRecord = {
      kind: "deviceEvent",
      data: { id: id(5), mills: at, eventType: DeviceEventType.Unknown },
    };
    await render(EntryEditDialog, { open: true, entry, onClose: () => {} });

    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeDisabled();
  });
});
