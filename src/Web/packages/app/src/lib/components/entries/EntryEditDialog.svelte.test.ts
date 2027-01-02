import type {} from "@vitest/browser-playwright";
import { tick, type Component } from "svelte";
import { overlayFocused, renderDialog as render } from "#lib/test-utils/overlay-focus.js";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import RecordZone from "#lib/test-stubs/RecordZone.test-stub.svelte";
import { BodySite, BolusType, DataSourceKind, DeviceEventType } from "#lib/api/index.js";
import type { EntryCategoryId, EntryRecord } from "#lib/constants/entry-categories.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";

const toastError = vi.hoisted(() => vi.fn());
const toastSuccess = vi.hoisted(() => vi.fn());
type ToastOptions = { action: { label: string; onClick: () => Promise<void> } };
const toastSaid = vi.hoisted(() => vi.fn((_message: string, _options: ToastOptions) => {}));
vi.mock("svelte-sonner", () => ({
  toast: Object.assign(toastSaid, { success: toastSuccess, error: toastError }),
}));

const refreshAll = vi.hoisted(() => vi.fn(async () => {}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  refreshAll,
}));

// What each form's handler received once its schema accepted the post, keyed by record kind and
// `create` or `update`.
const handlers = vi.hoisted(() => {
  type Saved = {
    id: string;
    correlationId?: string;
    duration?: number;
    immediateInsulin?: number;
    insulin?: number;
    insulinType?: string;
  };
  const names = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
  return Object.fromEntries(
    names.flatMap((name) => [
      [`${name}.create`, vi.fn(async (_request: unknown): Promise<Saved> => ({ id: "saved" }))],
      [`${name}.update`, vi.fn(async (_request: unknown): Promise<Saved> => ({ id: "saved" }))],
    ])
  );
});

// What each kind's delete and restore was called with, keyed by record kind and `remove` or
// `bulkRestore`.
const commands = vi.hoisted(() => {
  const names = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"];
  return Object.fromEntries(
    names.flatMap((name) => [
      [`${name}.remove`, vi.fn(async (_id: unknown): Promise<unknown> => ({ success: true }))],
      [
        `${name}.bulkRestore`,
        vi.fn(async (_ids: unknown): Promise<unknown> => ({ restored: [], conflicts: [] })),
      ],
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
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  const removal = (kind: string) => ({
    remove: remoteCommand(commands[`${kind}.remove`]),
    bulkRestore: remoteCommand(commands[`${kind}.bulkRestore`]),
  });
  return { form, formCoerce, z, schemas, removal };
}

vi.mock("#lib/api/generated/bolus.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("bolus"),
    create: form(formCoerce(schemas.CreateBolusRequestSchema), handlers["bolus.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpdateBolusRequestSchema })),
      handlers["bolus.update"]
    ),
  };
});
vi.mock("#lib/api/generated/carbIntakes.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("carbs"),
    create: form(formCoerce(schemas.CreateCarbIntakeRequestSchema), handlers["carbs.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpdateCarbIntakeRequestSchema })),
      handlers["carbs.update"]
    ),
  };
});
vi.mock("#lib/api/generated/bgChecks.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("bgCheck"),
    create: form(formCoerce(schemas.UpsertBGCheckRequestSchema), handlers["bgCheck.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpsertBGCheckRequestSchema })),
      handlers["bgCheck.update"]
    ),
  };
});
vi.mock("#lib/api/generated/notes.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("note"),
    create: form(formCoerce(schemas.UpsertNoteRequestSchema), handlers["note.create"]),
    update: form(
      formCoerce(z.object({ id: z.string(), request: schemas.UpsertNoteRequestSchema })),
      handlers["note.update"]
    ),
  };
});
vi.mock("#lib/api/generated/deviceEvents.generated.remote.js", async (importOriginal) => {
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("deviceEvent"),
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
  const { form, formCoerce, z, schemas, removal } = await kit();
  return {
    ...(await importOriginal<object>()),
    ...removal("basalInjection"),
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
const insulins = vi.hoisted(() => ({ current: [] as unknown[] }));
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getInsulins: () => remoteQuery(() => insulins.current) };
});
const addCarbIntakeFood = vi.hoisted(() => vi.fn(async (_request: unknown) => ({})));
vi.mock("#lib/api/generated/nutritions.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  addCarbIntakeFood,
}));

const siteKinds = vi.hoisted(() => ({ on: false }));
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const { SITE_MAP, SITE_SETTINGS } = await import("#lib/components/sites/site-fixtures.js");
  return {
    getSiteRotationSettings: () =>
      remoteQuery(() => (siteKinds.on ? SITE_SETTINGS : { kinds: [] })),
    getSiteZones: () => remoteQuery(() => SITE_MAP),
  };
});
const storedSites = vi.hoisted(() => ({ list: [] as unknown[] }));
vi.mock("#lib/api/generated/sitePlacements.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getSitePlacements: () => remoteQuery(() => ({ data: storedSites.list })) };
});

// Closing the dialog steps browser history back, which in the test runner leaves the test page.
// The Back button runs the callback the dialog gave the hook.
const back = vi.hoisted(() => ({ press: () => {} }));
vi.mock("#lib/hooks/dialog-history.svelte.js", () => ({
  useDialogHistory: (_isOpen: () => boolean, close: () => void) => {
    back.press = close;
  },
}));

import { create as createBolus } from "#lib/api/generated/bolus.generated.remote.js";
import { create as createCarbs } from "#lib/api/generated/carbIntakes.generated.remote.js";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";
import EntryEditDialog from "./EntryEditDialog.svelte";
import { NOT_SENT } from "./entry-update-request";
import { ENTRY_KINDS, STORED_ENTRIES, storedValues } from "./stored-entry-fixtures";

const at = Date.UTC(2026, 9, 27, 7, 30);
const id = (n: number) => `0192f0e4-0000-7000-8000-00000000000${n}`;
const GROUP = id(8);
const OTHER_GROUP = id(9);

const saveButton = () => page.getByRole("button", { name: "Save", exact: true });

async function enterMeal() {
  await page.getByLabelText("Insulin (U)").fill("2");
  await page.getByLabelText("Carbs (g)").fill("30");
}

async function addSection(name: string) {
  await page.getByRole("button", { name: "Add section" }).click();
  await page.getByRole("menuitem", { name }).click();
}

/**
 * Types into a number field key by key; `fill` refuses text that is not a number. Svelte writes the
 * bound value back a frame after each key, which erases "2e" when both keys come within one.
 */
async function typeInto(label: string, text: string) {
  await page.getByLabelText(label).click();
  for (const key of text) {
    await userEvent.keyboard(key);
    await tick();
  }
}

async function chooseBolusType(name: string) {
  await page.getByLabelText("Bolus type").click();
  await page.getByRole("option", { name }).click();
}

const received = (handler: string, call = 0) => handlers[handler].mock.calls[call][0];

describe("EntryEditDialog saves", () => {
  beforeEach(() => {
    for (const mock of [...Object.values(handlers), ...Object.values(commands)]) mock.mockClear();
    toastError.mockClear();
    toastSaid.mockClear();
    toastSuccess.mockClear();
    addCarbIntakeFood.mockClear();
    refreshAll.mockClear();
    insulins.current = [];
    pageState.data = { effectivePermissions: ["*"] };
  });

  it("creates a meal bolus as the create schemas take it", async () => {
    await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

    await enterMeal();
    await saveButton().click();

    await vi.waitFor(() => {
      expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      expect(handlers["carbs.create"]).toHaveBeenCalledOnce();
    });
    expect(handlers["bolus.create"].mock.calls[0][0]).not.toHaveProperty("mills");
  });

  it("sends what was typed and chosen in each section, also amounts between the steps of a field", async () => {
    const longActing = { isCurrent: true, role: "Basal", insulinCategory: "LongActing" };
    insulins.current = [
      { ...longActing, id: id(6), name: "Lantus" },
      { ...longActing, id: id(7), name: "Tresiba" },
    ];
    await render(EntryEditDialog, { open: true, entry: null, initialMills: at, onClose: () => {} });
    const choose = async (label: string, option: string) => {
      await page.getByLabelText(label, { exact: true }).click();
      await page.getByRole("option", { name: option }).click();
    };

    await page.getByLabelText("Insulin (U)").fill("2.03");
    await chooseBolusType("Square wave");
    await page.getByLabelText("Duration (min)").fill("90");
    await page.getByRole("button", { name: "Advanced" }).click();
    await page.getByLabelText("Programmed (U)").fill("2.5");
    await page.getByLabelText("Delivered (U)").fill("1.5");
    await page.getByLabelText("Insulin type").fill("Fiasp");
    await page.getByLabelText("Unabsorbed (U)").fill("0.4");
    await page.getByLabelText("Carbs (g)").fill("12.5");
    await addSection("BG checks");
    await page.getByLabelText("Glucose").fill("5.5");
    await choose("Type", "Sensor");
    await choose("Units", "mmol/L");
    await addSection("Device events");
    await choose("Event type", "Sensor start");
    await page.getByLabelText("Notes").fill("Left arm");
    await addSection("Long-acting injection");
    await page.getByText("Select insulin...").click();
    await page.getByRole("option", { name: "Tresiba" }).click();
    await page.getByLabelText("Units (U)").fill("18.3");

    await expect.element(saveButton()).toBeEnabled();
    await saveButton().click();

    await vi.waitFor(() => expect(handlers["basalInjection.create"]).toHaveBeenCalledOnce());
    const sent = {
      timestamp: "2026-10-27T07:30:00.000Z",
      utcOffset: expect.any(Number),
      recordId: expect.any(String),
      isRepeat: false,
      // The key of the form, which the framework posts with a keyed form that has no id field.
      id: expect.any(String),
    };
    expect(received("bolus.create")).toEqual({
      ...sent,
      insulin: 2.03,
      bolusType: "Square",
      duration: 90,
      programmed: 2.5,
      delivered: 1.5,
      insulinType: "Fiasp",
      unabsorbed: 0.4,
    });
    expect(received("carbs.create")).toEqual({ ...sent, carbs: 12.5 });
    expect(received("bgCheck.create")).toEqual({
      ...sent,
      glucose: 5.5,
      units: "Mmol",
      glucoseType: "Sensor",
    });
    expect(received("deviceEvent.create")).toEqual({
      ...sent,
      eventType: "SensorStart",
      notes: "Left arm",
    });
    expect(received("basalInjection.create")).toEqual({
      ...sent,
      patientInsulinId: id(7),
      units: 18.3,
    });
  });

  describe("the date and time, read in the zone of the browser", () => {
    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "Asia/Kolkata" });
    });
    afterEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    });
    const time = page.getByLabelText("Date & time");

    it("is the one of a new section too, and a cleared field keeps the last one", async () => {
      const entry: EntryRecord = { kind: "note", data: { id: id(4), mills: at, text: "Lunch" } };
      await render(EntryEditDialog, { open: true, entry, onClose: () => {} });
      await expect.element(time).toHaveValue("2026-10-27T13:00");

      await addSection("Carbs");
      await page.getByLabelText("Carbs (g)").fill("30");
      await time.fill("2026-10-27T13:10");
      await time.fill("");
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(handlers["note.update"]).toHaveBeenCalledOnce());
      const typed = "2026-10-27T07:40:00.000Z";
      expect(received("carbs.create")).toMatchObject({ timestamp: typed });
      expect(received("note.update")).toMatchObject({ request: { timestamp: typed } });
    });

    it("moves a section that an earlier save stored, when only the time changed since", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, initialMills: at, onClose });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await time.fill("2026-10-27T13:10");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["bolus.update"]).toHaveBeenCalledOnce();
      expect(received("bolus.update")).toMatchObject({
        id: id(1),
        request: { timestamp: "2026-10-27T07:40:00.000Z" },
      });
    });
  });

  it("starts a new entry at the time it is given", async () => {
    await render(EntryEditDialog, { open: true, entry: null, initialMills: at, onClose: () => {} });

    await enterMeal();
    await saveButton().click();

    await vi.waitFor(() => expect(handlers["bolus.create"]).toHaveBeenCalledOnce());
    expect(handlers["bolus.create"].mock.calls[0][0]).toMatchObject({
      timestamp: new Date(at).toISOString(),
    });
  });

  it("shows and takes the time on the clock of the page's records", async () => {
    await render(RecordZone, {
      component: EntryEditDialog as unknown as Component<Record<string, unknown>>,
      given: {
        open: true,
        entry: null,
        initialMills: Date.parse("2026-03-14T20:15:00Z"),
        onClose: () => {},
      },
      zone: "Asia/Kathmandu",
    });

    const time = page.getByLabelText("Date & time");
    await expect.element(time).toHaveValue("2026-03-15T02:00");
    await expect.element(page.getByText(/in the Asia\/Kathmandu time zone/)).toBeVisible();
    await time.fill("2026-03-15T03:00");
    await enterMeal();
    await saveButton().click();

    await vi.waitFor(() => expect(handlers["bolus.create"]).toHaveBeenCalledOnce());
    expect(handlers["bolus.create"].mock.calls[0][0]).toMatchObject({
      timestamp: "2026-03-14T21:15:00.000Z",
    });
  });

  it("stops saving and stays open when the server refuses a record", async () => {
    handlers["bolus.create"].mockRejectedValueOnce({
      status: 400,
      body: { message: "Insulin is too high" },
    });
    const onClose = vi.fn();
    await render(EntryEditDialog, { open: true, entry: null, onClose });

    await enterMeal();
    await saveButton().click();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalledWith("Insulin is too high"));
    await expect.element(page.getByRole("button", { name: "Save", exact: true })).toBeEnabled();
    expect(onClose).not.toHaveBeenCalled();
  });

  describe.each([
    ["America/Los_Angeles", Date.UTC(2025, 11, 11, 4), -480],
    ["America/Los_Angeles", Date.UTC(2025, 6, 11, 4), -420],
    ["Australia/Adelaide", Date.UTC(2025, 11, 11, 4), 630],
    ["Australia/Adelaide", Date.UTC(2025, 6, 11, 4), 570],
  ])("in %s at %i", (timezoneId, initialMills, utcOffset) => {
    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId });
    });
    afterEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    });

    it("sends the UTC offset at the time of each new record", async () => {
      await render(EntryEditDialog, {
        open: true,
        entry: null,
        initialMills,
        onClose: () => {},
      });
      for (const name of ["BG checks", "Notes", "Device events", "Long-acting injection"]) {
        await page.getByRole("button", { name: "Add section" }).click();
        await page.getByRole("menuitem", { name }).click();
      }
      await enterMeal();
      await page.getByLabelText("Glucose").fill("120");
      await page.getByLabelText("Units (U)").fill("10");
      await saveButton().click();

      for (const kind of ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"]) {
        await vi.waitFor(() => expect(handlers[`${kind}.create`], kind).toHaveBeenCalledOnce());
        expect(handlers[`${kind}.create`].mock.calls[0][0], kind).toMatchObject({
          timestamp: new Date(initialMills).toISOString(),
          utcOffset,
        });
      }
    });
  });

  it("sends the offset of the page's zone, and the insulins of its day, where the page names one", async () => {
    // 02:00 on 15 March in Kathmandu, where 14 March is over.
    const initialMills = Date.parse("2026-03-14T20:15:00Z");
    pageState.data.reportTimeZone = "Asia/Kathmandu";
    insulins.current = [
      { id: "d", name: "Lantus", role: "Basal", isCurrent: false, endDate: "2026-03-14" },
      {
        id: "0192f0e4-0000-7000-8000-0000000000e1",
        name: "Tresiba",
        role: "Basal",
        isCurrent: true,
        startDate: "2026-03-15",
      },
    ];
    try {
      await render(RecordZone, {
        component: EntryEditDialog as unknown as Component<Record<string, unknown>>,
        given: { open: true, entry: null, initialMills, onClose: () => {} },
        zone: "Asia/Kathmandu",
      });
      for (const name of ["BG checks", "Notes", "Device events", "Long-acting injection"]) {
        await page.getByRole("button", { name: "Add section" }).click();
        await page.getByRole("menuitem", { name }).click();
      }
      await enterMeal();
      await page.getByLabelText("Glucose").fill("120");
      await page.getByLabelText("Units (U)").fill("10");
      await page.getByText("Select insulin...").last().click();
      await expect.element(page.getByRole("option", { name: /Lantus/ })).not.toBeInTheDocument();
      await page.getByRole("option", { name: /Tresiba/ }).click();
      await saveButton().click();

      for (const kind of ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"]) {
        await vi.waitFor(() => expect(handlers[`${kind}.create`], kind).toHaveBeenCalledOnce());
        expect(handlers[`${kind}.create`].mock.calls[0][0], kind).toMatchObject({
          timestamp: "2026-03-14T20:15:00.000Z",
          utcOffset: 345,
        });
      }
    } finally {
      delete pageState.data.reportTimeZone;
      insulins.current = [];
    }
  });

  it.each([330, undefined])("keeps the offset of a stored record, %s", async (utcOffset) => {
    await render(EntryEditDialog, {
      open: true,
      entry: {
        kind: "note",
        data: { id: "0192f0e4-0000-7000-8000-000000000001", mills: at, text: "walk", utcOffset },
      },
      onClose: () => {},
    });

    await page.getByRole("button", { name: "Save changes" }).click();

    await vi.waitFor(() => expect(handlers["note.update"]).toHaveBeenCalledOnce());
    const { request } = handlers["note.update"].mock.calls[0][0] as {
      request: { utcOffset?: number };
    };
    expect(request.utcOffset).toBe(utcOffset);
  });

  it("offers a new injection the insulins of the day its offset gives", async () => {
    await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/Los_Angeles" });
    pageState.data.reportTimeZone = "Asia/Tokyo";
    insulins.current = [
      { id: "d", name: "Lantus", role: "Basal", isCurrent: false, endDate: "2026-03-10" },
    ];
    try {
      const mills = Date.parse("2026-03-11T03:00:00Z");
      await render(EntryEditDialog, {
        open: true,
        entry: null,
        initialMills: mills,
        onClose: () => {},
      });
      await page.getByRole("button", { name: "Add section" }).click();
      await page.getByRole("menuitem", { name: "Long-acting injection" }).click();
      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: /Lantus/ })).toBeVisible();
    } finally {
      delete pageState.data.reportTimeZone;
      insulins.current = [];
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    }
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
      await overlayFocused();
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

  describe("the place on the body", () => {
    const useSuggestion = (n = 0) =>
      page.getByRole("button", { name: "Use Left buttock" }).nth(n).click();
    const deviceEvent = (eventType: DeviceEventType): EntryRecord => ({
      kind: "deviceEvent",
      data: { id: id(5), mills: at, eventType },
    });

    beforeEach(() => {
      siteKinds.on = true;
      storedSites.list = [];
      return () => {
        siteKinds.on = false;
      };
    });

    it("is not asked for while its kind is off", async () => {
      siteKinds.on = false;
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      await expect.element(page.getByLabelText("Insulin (U)")).toBeVisible();
      expect(page.getByTestId("site-picker").elements()).toHaveLength(0);
    });

    it("is not asked for with a dose by a person who may not change device events", async () => {
      const before = pageState.data;
      pageState.data = { effectivePermissions: ["treatments.readwrite", "devices.read"] };
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      await expect.element(page.getByLabelText("Insulin (U)")).toBeVisible();
      expect(page.getByTestId("site-picker").elements()).toHaveLength(0);
      pageState.data = before;
    });

    it("goes with a new bolus and a new injection", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      await enterMeal();
      await useSuggestion();
      await addSection("Long-acting injection");
      await page.getByLabelText("Units (U)").fill("10");
      await useSuggestion();
      await saveButton().click();

      await vi.waitFor(() => expect(handlers["basalInjection.create"]).toHaveBeenCalledOnce());
      const site = { zone: BodySite.BackLeftButtock };
      expect(received("bolus.create")).toMatchObject({ site });
      expect(received("basalInjection.create")).toMatchObject({ site });
    });

    it("is not sent when the person selects none", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(handlers["bolus.create"]).toHaveBeenCalledOnce());
      expect(received("bolus.create")).not.toHaveProperty("site");
    });

    it("is asked for only with an event that puts something in", async () => {
      const { rerender } = await render(EntryEditDialog, {
        open: true,
        entry: deviceEvent(DeviceEventType.ReservoirChange),
        onClose: () => {},
      });
      await expect.element(page.getByLabelText("Event type")).toBeVisible();
      expect(page.getByTestId("site-picker").elements()).toHaveLength(0);

      await rerender({ entry: deviceEvent(DeviceEventType.SiteChange) });
      await expect.element(page.getByTestId("site-picker")).toBeVisible();
    });

    it("shows the place that is stored for an event, and sends only a new one", async () => {
      storedSites.list = [{ bodySite: BodySite.FrontLeftLowerAbdomen }];
      const props = {
        open: true,
        entry: deviceEvent(DeviceEventType.SiteChange),
        onClose: () => {},
      };
      const { rerender } = await render(EntryEditDialog, props);
      await expect.element(page.getByTestId("selected-zone")).toBeInTheDocument();
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(handlers["deviceEvent.update"]).toHaveBeenCalledOnce());
      expect(received("deviceEvent.update")).not.toHaveProperty("request.site");

      await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
      await rerender({ ...props, open: false });
      await rerender(props);
      await overlayFocused();
      await useSuggestion();
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(handlers["deviceEvent.update"]).toHaveBeenCalledTimes(2));
      expect(received("deviceEvent.update", 1)).toMatchObject({
        request: { site: { zone: BodySite.BackLeftButtock } },
      });
    });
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

    it("keeps the amount and time of a record when its section is removed and added again", async () => {
      const [entry, carbs] = stored;
      await render(EntryEditDialog, {
        open: true,
        entry,
        correlatedRecords: [carbs],
        onClose: () => {},
      });

      const amount = page.getByLabelText("Carbs (g)");
      await page.getByRole("button", { name: "Remove carbs" }).click();
      await expect.element(amount).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Add section" }).click();
      await page.getByRole("menuitem", { name: "Carbs" }).click();
      await expect.element(amount).toHaveValue(30);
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

    expect(received("bolus.update")).toMatchObject({
      request: {
        duration: 30,
        programmed: 2.5,
        delivered: 2,
        insulinType: "Fiasp",
        unabsorbed: 0.5,
      },
    });
    expect(received("carbs.update")).toMatchObject({
      request: { carbTime: 15, absorptionTime: 180 },
    });
    expect(received("deviceEvent.update")).toMatchObject({ request: { notes: "New site" } });
    expect(received("basalInjection.update")).toMatchObject({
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

  describe("as one meal", () => {
    it("gives new carbs the id the server gave the new bolus", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).not.toHaveProperty("correlationId");
      expect(received("carbs.create")).toMatchObject({ carbs: 30, correlationId: GROUP });
    });

    it("gives a new note the id of the dose it is saved with", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await addSection("Notes");
      await page.getByLabelText("Insulin (U)").fill("2");
      await page.getByLabelText("Text").fill("pizza");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("note.create")).toMatchObject({ text: "pizza", correlationId: GROUP });
    });

    it("gives a new injection the id of the note saved before it", async () => {
      handlers["note.create"].mockResolvedValueOnce({ id: id(4), correlationId: GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await addSection("Notes");
      await addSection("Long-acting injection");
      await page.getByLabelText("Text").fill("late");
      await page.getByLabelText("Units (U)").fill("10");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("basalInjection.create")).toMatchObject({ correlationId: GROUP });
    });

    it("moves a stored note without an id to the group of the dose added to it", async () => {
      handlers["carbs.create"].mockResolvedValueOnce({ id: id(2), correlationId: GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, {
        open: true,
        entry: { kind: "note", data: { id: id(4), mills: at, text: "pizza" } },
        onClose,
      });

      await addSection("Carbs");
      await page.getByLabelText("Carbs (g)").fill("45");
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("note.update")).toMatchObject({
        id: id(4),
        request: { text: "pizza", correlationId: GROUP },
      });
    });

    it.each([
      {
        entry: { kind: "bolus", data: { id: id(1), mills: at, insulin: 2, correlationId: GROUP } },
        section: "Carbs",
        field: "Carbs (g)",
        stored: "bolus.update",
        added: "carbs.create",
      },
      {
        entry: { kind: "carbs", data: { id: id(2), mills: at, carbs: 30, correlationId: GROUP } },
        section: "Insulin",
        field: "Insulin (U)",
        stored: "carbs.update",
        added: "bolus.create",
      },
    ] as const)(
      "gives $added the id of the stored entry, which keeps its own",
      async ({ entry, section, field, stored, added }) => {
        const onClose = vi.fn();
        await render(EntryEditDialog, { open: true, entry, onClose });

        await addSection(section);
        await page.getByLabelText(field).fill("5");
        await page.getByRole("button", { name: "Save changes" }).click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(received(added)).toMatchObject({ correlationId: GROUP });
        expect(received(stored)).not.toHaveProperty("request.correlationId");
      }
    );

    it("gives a stored entry without an id the one the server gave the new section", async () => {
      handlers["carbs.create"].mockResolvedValueOnce({ id: id(2), correlationId: GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, {
        open: true,
        entry: { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } },
        onClose,
      });

      await addSection("Carbs");
      await page.getByLabelText("Carbs (g)").fill("30");
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("carbs.create")).not.toHaveProperty("correlationId");
      expect(received("bolus.update")).toMatchObject({
        id: id(1),
        request: { correlationId: GROUP },
      });
    });

    it("sends no id for a stored pair, so the server keeps the pair", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, {
        open: true,
        entry: { kind: "bolus", data: { id: id(1), mills: at, insulin: 2, correlationId: GROUP } },
        correlatedRecords: [
          { kind: "carbs", data: { id: id(2), mills: at, carbs: 30, correlationId: GROUP } },
        ],
        onClose,
      });

      await page.getByLabelText("Insulin (U)").fill("3");
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update")).toMatchObject({ request: { insulin: 3 } });
      expect(received("bolus.update")).not.toHaveProperty("request.correlationId");
      expect(received("carbs.update")).not.toHaveProperty("request.correlationId");
    });

    it("saves each amount to its own record when the group holds two of a kind", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, {
        open: true,
        entry: { kind: "bolus", data: { id: id(1), mills: at, insulin: 2, correlationId: GROUP } },
        correlatedRecords: [
          { kind: "carbs", data: { id: id(2), mills: at, carbs: 30, correlationId: GROUP } },
          { kind: "carbs", data: { id: id(3), mills: at, carbs: 12, correlationId: GROUP } },
        ],
        onClose,
      });

      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["carbs.update"]).toHaveBeenCalledOnce();
      expect(received("carbs.update")).toMatchObject({ id: id(2), request: { carbs: 30 } });
    });
  });

  describe("when a section fails", () => {
    it("skips the saved bolus on the second save and joins the carbs to it", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["carbs.create"].mockRejectedValueOnce({
        status: 400,
        body: { message: "Carbs are too high" },
      });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(toastError).toHaveBeenCalledWith("Carbs are too high"));
      const partlySaved = page.getByText("Nocturne saved some of these sections.");
      await expect.element(partlySaved).toBeVisible();
      expect(onClose).not.toHaveBeenCalled();

      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      expect(handlers["bolus.update"]).not.toHaveBeenCalled();
      expect(received("carbs.create", 1)).toMatchObject({ carbs: 30, correlationId: GROUP });
    });

    it("offers no removal of the section that is stored", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      const remove = (name: string) => page.getByRole("button", { name: `Remove ${name}` });

      await enterMeal();
      await expect.element(remove("insulin")).toBeVisible();
      await saveButton().click();
      await expect.element(page.getByText("Nocturne saved some of these sections.")).toBeVisible();

      await expect.element(remove("insulin")).not.toBeInTheDocument();
      await expect.element(remove("carbs")).toBeVisible();
    });

    it("updates the saved bolus on the second save when it was changed since", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText("Insulin (U)").fill("3");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      expect(received("bolus.update")).toMatchObject({ id: id(1), request: { insulin: 3 } });
    });

    it("saves an unchanged stored bolus again when only the second save gives it a group", async () => {
      handlers["carbs.create"]
        .mockRejectedValueOnce({ status: 500 })
        .mockResolvedValueOnce({ id: id(2), correlationId: GROUP });
      handlers["bolus.update"].mockResolvedValueOnce({ id: id(1) });
      const onClose = vi.fn();
      const entry: EntryRecord = { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } };
      await render(EntryEditDialog, { open: true, entry, onClose });

      await addSection("Carbs");
      await page.getByLabelText("Carbs (g)").fill("30");
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update", 1)).toMatchObject({ request: { correlationId: GROUP } });
    });

    it("saves a section again whose last save failed, also when it holds what was saved before", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["bolus.update"].mockRejectedValueOnce({ status: 500 });
      handlers["carbs.create"]
        .mockRejectedValueOnce({ status: 500 })
        .mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText("Insulin (U)").fill("5");
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(2));
      await page.getByLabelText("Insulin (U)").fill("2");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update", 1)).toMatchObject({ request: { insulin: 2 } });
    });

    it.each([
      { answer: "was lost", status: 500, kept: false },
      { answer: "was a refusal", status: 409, kept: true },
    ])(
      "lists the value put back as unchanged when the answer $answer: $kept",
      async ({ status, kept }) => {
        handlers["bolus.update"].mockRejectedValueOnce({ status });
        const entry: EntryRecord = { kind: "bolus", data: { id: id(1), mills: at, insulin: 2 } };
        const onClose = vi.fn();
        await render(EntryEditDialog, { open: true, entry, onClose });
        const unchanged = (call: number) =>
          (received("bolus.update", call) as { request: { unchanged: string[] } }).request
            .unchanged;

        await page.getByLabelText("Insulin (U)").fill("3");
        await page.getByRole("button", { name: "Save changes" }).click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await page.getByLabelText("Insulin (U)").fill("2");
        await page.getByRole("button", { name: "Save changes" }).click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());

        expect(unchanged(0)).toEqual(expect.arrayContaining(["timestamp", "duration"]));
        expect(unchanged(0)).not.toContain("insulin");
        expect(unchanged(1).includes("insulin")).toBe(kept);
      }
    );

    it("sends a record this dialog created whole", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText("Insulin (U)").fill("5");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update")).not.toHaveProperty("request.unchanged");
    });

    it("names each section that failed", async () => {
      handlers["bolus.create"].mockRejectedValueOnce({ status: 500 });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      expect(toastError.mock.calls[0][0]).toMatch(/bolus.*carb intake/);
    });

    it("joins a bolus saved on the second save to the carbs the first one saved", async () => {
      handlers["bolus.create"].mockRejectedValueOnce({ status: 500 });
      handlers["carbs.create"].mockResolvedValueOnce({ id: id(2), correlationId: OTHER_GROUP });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["carbs.create"]).toHaveBeenCalledOnce();
      expect(received("bolus.create", 1)).toMatchObject({ correlationId: OTHER_GROUP });
    });
  });

  describe("a stored meal", () => {
    const bolus: EntryRecord = {
      kind: "bolus",
      data: { id: id(1), mills: at, insulin: 4, correlationId: GROUP },
    };
    const carbs: EntryRecord = {
      kind: "carbs",
      data: { id: id(2), mills: at, carbs: 45, correlationId: GROUP },
    };
    const note: EntryRecord = {
      kind: "note",
      data: { id: id(4), mills: at, text: "Lunch", correlationId: GROUP },
    };
    const save = page.getByRole("button", { name: "Save changes" });
    const deleteButton = page.getByRole("button", { name: "Delete" });
    const removeCarbs = page.getByRole("button", { name: "Remove carbs" });
    const carbsGo = page.getByText("Carbs, 45 g, will be deleted when you save.");

    async function open(correlatedRecords: EntryRecord[] = [carbs]) {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: bolus, correlatedRecords, onClose });
      return onClose;
    }

    describe("a removed section", () => {
      it("is deleted when the dialog saves, after the other half is saved without a new id", async () => {
        const onClose = await open();

        await removeCarbs.click();
        await expect.element(carbsGo).toBeVisible();
        await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
        expect(commands["carbs.remove"]).not.toHaveBeenCalled();
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["carbs.remove"].mock.calls).toEqual([[id(2)]]);
        expect(commands["bolus.remove"]).not.toHaveBeenCalled();
        expect(handlers["carbs.update"]).not.toHaveBeenCalled();
        expect(received("bolus.update")).toMatchObject({ id: id(1), request: { insulin: 4 } });
        expect(received("bolus.update")).not.toHaveProperty("request.correlationId");
        expect(handlers["bolus.update"].mock.invocationCallOrder[0]).toBeLessThan(
          commands["carbs.remove"].mock.invocationCallOrder[0]
        );
        expect(refreshAll).toHaveBeenCalledOnce();
      });

      it.each([
        { way: "Keep", bringBack: () => page.getByRole("button", { name: "Keep" }).click() },
        { way: "adding it again", bringBack: () => addSection("Carbs") },
      ])("comes back as it was stored with $way", async ({ bringBack }) => {
        const onClose = await open();

        await page.getByLabelText("Carbs (g)").fill("60");
        await removeCarbs.click();
        await bringBack();

        await expect.element(carbsGo).not.toBeInTheDocument();
        await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(45);
        await save.click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(received("carbs.update")).toMatchObject({ id: id(2), request: { carbs: 45 } });
        expect(commands["carbs.remove"]).not.toHaveBeenCalled();
      });

      it("is not deleted when the dialog is canceled", async () => {
        const onClose = await open();

        await removeCarbs.click();
        await page.getByRole("button", { name: "Cancel" }).click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["carbs.remove"]).not.toHaveBeenCalled();
      });

      it("is not deleted when a save fails, and is deleted by the retry", async () => {
        handlers["bolus.update"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open();

        await removeCarbs.click();
        await save.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledWith("Failed to save bolus"));
        await expect.element(save).toBeEnabled();
        expect(commands["carbs.remove"]).not.toHaveBeenCalled();
        await expect.element(carbsGo).toBeVisible();

        await save.click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["carbs.remove"]).toHaveBeenCalledOnce();
      });

      it("is the only thing left for the retry when just its delete failed", async () => {
        handlers["bolus.update"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
        commands["carbs.remove"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open([carbs, note]);

        await removeCarbs.click();
        await page.getByRole("button", { name: "Remove note" }).click();
        await save.click();
        await vi.waitFor(() =>
          expect(toastError).toHaveBeenCalledWith(
            "Nocturne could not confirm that it deleted 45 g. Try again."
          )
        );
        await expect.element(carbsGo).toBeVisible();
        await expect.element(page.getByText("This note will be deleted")).not.toBeInTheDocument();
        expect(onClose).not.toHaveBeenCalled();

        await save.click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(handlers["bolus.update"]).toHaveBeenCalledOnce();
        expect(commands["note.remove"]).toHaveBeenCalledOnce();
        expect(commands["carbs.remove"]).toHaveBeenCalledTimes(2);
      });

      it("counts as deleted when another device deleted it first", async () => {
        commands["carbs.remove"].mockRejectedValueOnce({ status: 404 });
        const onClose = await open();

        await removeCarbs.click();
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(toastError).not.toHaveBeenCalled();
      });

      it("makes a new record when it is added again after its delete", async () => {
        commands["note.remove"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open([carbs, note]);

        await removeCarbs.click();
        await page.getByRole("button", { name: "Remove note" }).click();
        await save.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await addSection("Carbs");
        await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(null);
        await page.getByLabelText("Carbs (g)").fill("20");
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(received("carbs.create")).toMatchObject({ carbs: 20, correlationId: GROUP });
        expect(handlers["carbs.update"]).not.toHaveBeenCalled();
      });
    });

    it("cannot be removed or deleted in the part whose kind the viewer cannot write", async () => {
      pageState.data = { effectivePermissions: ["treatments.readwrite"] };
      const check: EntryRecord = {
        kind: "bgCheck",
        data: { id: id(3), mills: at, glucose: 120, correlationId: GROUP },
      };
      const onClose = await open([carbs, check]);

      await expect.element(removeCarbs).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Remove BG check" }))
        .not.toBeInTheDocument();
      await expect
        .element(page.getByText("You do not have permission to change a BG check."))
        .toBeVisible();
      await deleteButton.click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(commands["bgCheck.remove"]).not.toHaveBeenCalled();
      expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U and 45 g");
    });

    it("is saved without the part whose kind the viewer cannot write", async () => {
      pageState.data = { effectivePermissions: ["treatments.readwrite"] };
      const onClose = await open([
        carbs,
        { kind: "bgCheck", data: { id: id(3), mills: at, glucose: 120, correlationId: GROUP } },
      ]);

      await removeCarbs.click();
      await save.click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["bgCheck.update"]).not.toHaveBeenCalled();
      expect(handlers["bolus.update"]).toHaveBeenCalledOnce();
      expect(commands["carbs.remove"]).toHaveBeenCalledOnce();
    });

    describe("with a long-acting injection", () => {
      const injection: EntryRecord = {
        kind: "basalInjection",
        data: {
          id: id(6),
          mills: at,
          utcOffset: 60,
          units: 18,
          notes: "Left leg",
          dataSource: "manual",
          correlationId: GROUP,
          insulinContext: { patientInsulinId: id(7), insulinName: "Lantus" },
        },
      };
      const parts = [bolus, carbs, injection];
      const stored = {
        id: id(6),
        request: {
          timestamp: new Date(at).toISOString(),
          utcOffset: 60,
          units: 18,
          notes: "Left leg",
          dataSource: "manual",
          patientInsulinId: id(7),
          unchanged: [
            "timestamp",
            "utcOffset",
            "device",
            "app",
            "dataSource",
            "patientInsulinId",
            "units",
            "notes",
            "correlationId",
          ],
        },
      };

      async function openBy(entry: EntryRecord) {
        const onClose = vi.fn();
        const correlatedRecords = parts.filter((part) => part !== entry);
        await render(EntryEditDialog, { open: true, entry, correlatedRecords, onClose });
        return onClose;
      }

      it.each(parts.map((entry) => ({ kind: entry.kind, entry })))(
        "opened by its $kind shows all three, and a save without a change keeps the injection",
        async ({ entry }) => {
          const onClose = await openBy(entry);

          await expect.element(page.getByLabelText("Insulin (U)")).toHaveValue(4);
          await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(45);
          await expect.element(page.getByLabelText("Units (U)")).toHaveValue(18);
          await expect.element(page.getByLabelText("Notes")).toHaveValue("Left leg");
          await expect.element(page.getByText("Lantus")).toBeVisible();
          await save.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(handlers["basalInjection.update"]).toHaveBeenCalledOnce();
          expect(received("basalInjection.update")).toEqual(stored);
          expect(handlers["basalInjection.create"]).not.toHaveBeenCalled();
          expect(commands["basalInjection.remove"]).not.toHaveBeenCalled();
        }
      );

      it("keeps the injection as it is stored when only the carbs are changed", async () => {
        const onClose = await openBy(bolus);

        await page.getByLabelText("Carbs (g)").fill("50");
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(received("carbs.update")).toMatchObject({ id: id(2), request: { carbs: 50 } });
        expect(received("basalInjection.update")).toEqual(stored);
      });

      it("changes only the injection when only its units are changed", async () => {
        const onClose = await openBy(bolus);

        await page.getByLabelText("Units (U)").fill("20");
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(received("basalInjection.update")).toEqual({
          ...stored,
          request: {
            ...stored.request,
            units: 20,
            unchanged: stored.request.unchanged.filter((field) => field !== "units"),
          },
        });
        expect(received("bolus.update")).toMatchObject({ id: id(1), request: { insulin: 4 } });
        expect(received("carbs.update")).toMatchObject({ id: id(2), request: { carbs: 45 } });
      });

      it.each([
        { part: "long-acting injection", kind: "basalInjection", recordId: id(6) },
        { part: "insulin", kind: "bolus", recordId: id(1) },
        { part: "carbs", kind: "carbs", recordId: id(2) },
      ])("deletes only the $part when only it is removed", async ({ part, kind, recordId }) => {
        const onClose = await openBy(bolus);

        await page.getByRole("button", { name: `Remove ${part}` }).click();
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        for (const other of ["bolus", "carbs", "basalInjection"]) {
          const removed = other === kind;
          expect(commands[`${other}.remove`].mock.calls).toEqual(removed ? [[recordId]] : []);
          expect(handlers[`${other}.update`]).toHaveBeenCalledTimes(removed ? 0 : 1);
        }
      });
    });

    describe("Delete", () => {
      it("takes both records of a kind that the group holds twice", async () => {
        const more: EntryRecord = {
          kind: "carbs",
          data: { id: id(3), mills: at, carbs: 12, correlationId: GROUP },
        };
        const onClose = await open([carbs, more]);

        await deleteButton.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["carbs.remove"].mock.calls).toEqual([[id(2)], [id(3)]]);
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U, 45 g, and 12 g");
      });

      it("offers the Undo of a record whose delete worked but whose answer was lost", async () => {
        commands["bolus.remove"]
          .mockRejectedValueOnce(new TypeError("Failed to fetch"))
          .mockRejectedValueOnce({ status: 429 })
          .mockRejectedValueOnce({ status: 404 });
        const onClose = await open();

        await deleteButton.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await deleteButton.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(2));
        await deleteButton.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 45 g and 4 U");
      });

      it("refreshes the page after a Cancel when the answer was lost", async () => {
        commands["bolus.remove"].mockRejectedValueOnce(new TypeError("Failed to fetch"));
        await open([]);

        await deleteButton.click();
        await vi.waitFor(() =>
          expect(toastError).toHaveBeenCalledWith(
            "Nocturne could not confirm that it deleted 4 U. Try again."
          )
        );
        await page.getByRole("button", { name: "Cancel" }).click();

        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      });

      it("offers no Undo of a record that another device deleted", async () => {
        commands["bolus.remove"].mockRejectedValueOnce({ status: 404 });
        const onClose = await open();

        await deleteButton.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 45 g");
      });

      it("says that a newer record is in the place of one that Undo cannot restore", async () => {
        commands["bolus.bulkRestore"].mockResolvedValueOnce({ restored: [], conflicts: [id(1)] });
        await open();

        await deleteButton.click();
        await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledOnce());
        await toastSaid.mock.calls[0][1].action.onClick();

        expect(toastError.mock.calls).toEqual([
          ["Nocturne did not restore 4 U, because newer records exist."],
        ]);
      });

      it("names what went, and Undo restores all of it", async () => {
        const onClose = await open([carbs, note]);

        await deleteButton.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        const [message, { action }] = toastSaid.mock.calls[0];
        expect(message).toBe("Deleted 4 U, 45 g, and a note");
        expect(action.label).toBe("Undo");
        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());

        await action.onClick();
        expect(commands["bolus.bulkRestore"].mock.calls).toEqual([[[id(1)]]]);
        expect(commands["carbs.bulkRestore"].mock.calls).toEqual([[[id(2)]]]);
        expect(commands["note.bulkRestore"].mock.calls).toEqual([[[id(4)]]]);
        expect(refreshAll).toHaveBeenCalledTimes(2);
      });

      it("offers what an Undo could not restore again", async () => {
        commands["carbs.bulkRestore"].mockRejectedValueOnce({ status: 500 });
        await open();

        await deleteButton.click();
        await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledOnce());
        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
        await toastSaid.mock.calls[0][1].action.onClick();

        expect(refreshAll).toHaveBeenCalledTimes(2);
        expect(toastSuccess).not.toHaveBeenCalled();
        const [message, { action }] = toastError.mock.calls[0];
        expect(message).toBe("Nocturne did not restore 45 g. Try again.");
        await action.onClick();
        expect(commands["carbs.bulkRestore"]).toHaveBeenCalledTimes(2);
        expect(commands["bolus.bulkRestore"]).toHaveBeenCalledOnce();
        expect(toastSuccess.mock.calls).toEqual([["Entry restored"]]);
      });

      it("tells a long-acting injection from the bolus, stored before or by this dialog", async () => {
        const injection: EntryRecord = {
          kind: "basalInjection",
          data: { id: id(6), mills: at, units: 18, correlationId: GROUP },
        };
        const message = "Deleted 4 U and 18 U of long-acting insulin";
        const onClose = await open([injection]);
        await deleteButton.click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(toastSaid.mock.calls[0][0]).toBe(message);
        await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

        handlers["basalInjection.create"].mockResolvedValueOnce({ id: id(6), units: 18 } as never);
        handlers["bolus.update"].mockRejectedValueOnce({ status: 500 });
        await open([]);
        await addSection("Long-acting injection");
        await page.getByLabelText("Units (U)").fill("18");
        await save.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await deleteButton.click();
        await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledTimes(2));
        expect(toastSaid.mock.calls[1][0]).toBe(message);
      });

      it("takes the carbs this dialog created, with the amounts that are stored", async () => {
        handlers["carbs.create"].mockResolvedValueOnce({ id: id(3), carbs: 20 } as never);
        handlers["bolus.update"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open([]);

        await page.getByLabelText("Insulin (U)").fill("5");
        await addSection("Carbs");
        await page.getByLabelText("Carbs (g)").fill("20");
        await save.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await deleteButton.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["bolus.remove"].mock.calls).toEqual([[id(1)]]);
        expect(commands["carbs.remove"].mock.calls).toEqual([[id(3)]]);
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U and 20 g");
      });

      it("stays open when a part fails, and the Undo after the retry restores both parts", async () => {
        commands["carbs.remove"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open();

        await deleteButton.click();
        await vi.waitFor(() =>
          expect(toastError).toHaveBeenCalledWith(
            "Nocturne could not confirm that it deleted 45 g. Try again."
          )
        );
        expect(onClose).not.toHaveBeenCalled();
        expect(toastSaid).not.toHaveBeenCalled();
        await expect.element(page.getByLabelText("Insulin (U)")).not.toBeInTheDocument();

        await deleteButton.click();
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        expect(commands["bolus.remove"]).toHaveBeenCalledOnce();
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U and 45 g");
      });

      it("gives carbs that are added after the ones this dialog created were deleted an id of their own", async () => {
        handlers["carbs.create"].mockImplementationOnce(async (sent) => ({
          id: (sent as { recordId: string }).recordId,
          correlationId: GROUP,
        }));
        handlers["bolus.update"].mockRejectedValueOnce({ status: 500 });
        commands["bolus.remove"].mockRejectedValueOnce({ status: 500 });
        const onClose = await open([]);

        await addSection("Carbs");
        await page.getByLabelText("Carbs (g)").fill("20");
        await save.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await deleteButton.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(2));
        await addSection("Carbs");
        await page.getByLabelText("Carbs (g)").fill("30");
        await save.click();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        const [first, second] = [0, 1].map(
          (call) => received("carbs.create", call) as { recordId: string; isRepeat: boolean }
        );
        expect(commands["carbs.remove"].mock.calls).toEqual([[first.recordId]]);
        expect(second.recordId).not.toBe(first.recordId);
        expect(second.isRepeat).toBe(false);
      });

      describe("after the answer to the create of its carbs was lost", () => {
        async function loseCarbs(reason: unknown = new TypeError("Failed to fetch")) {
          handlers["carbs.create"].mockRejectedValueOnce(reason);
          handlers["bolus.update"].mockResolvedValueOnce({
            id: id(1),
            correlationId: GROUP,
            insulin: 4,
          });
          const onClose = await open([]);
          await addSection("Carbs");
          await page.getByLabelText("Carbs (g)").fill("45");
          await save.click();
          await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
          await expect.element(save).toBeEnabled();
          const { recordId } = received("carbs.create") as { recordId: string };
          return { onClose, recordId };
        }

        it("takes them too", async () => {
          const { onClose, recordId } = await loseCarbs();

          await deleteButton.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(commands["carbs.remove"].mock.calls).toEqual([[recordId]]);
          expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U and 45 g");
        });

        it("does not name them when they were never stored", async () => {
          commands["carbs.remove"].mockRejectedValueOnce({ status: 404 });
          const { onClose } = await loseCarbs();

          await deleteButton.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U");
        });

        it("leaves their removal to the save, and Keep brings them back", async () => {
          const { onClose, recordId } = await loseCarbs();

          await removeCarbs.click();
          await expect.element(carbsGo).toBeVisible();
          await page.getByRole("button", { name: "Keep" }).click();
          await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(45);
          await removeCarbs.click();
          await save.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(commands["carbs.remove"].mock.calls).toEqual([[recordId]]);
          expect(handlers["carbs.create"]).toHaveBeenCalledOnce();
        });

        it("keeps their id for the next save when they were not stored", async () => {
          commands["carbs.remove"].mockRejectedValueOnce({ status: 404 });
          commands["bolus.remove"].mockRejectedValueOnce({ status: 500 });
          const { onClose, recordId } = await loseCarbs();

          await deleteButton.click();
          await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(2));
          await save.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(received("carbs.create", 1)).toMatchObject({ recordId, isRepeat: true });
        });

        it("asks for nothing to be deleted when the server refused them", async () => {
          const { onClose } = await loseCarbs({ status: 400, body: { message: "Too high" } });

          await removeCarbs.click();
          await expect.element(carbsGo).not.toBeInTheDocument();
          await deleteButton.click();

          await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
          expect(commands["carbs.remove"]).not.toHaveBeenCalled();
        });
      });

      it("offers the Undo of the part that went when the dialog is canceled", async () => {
        commands["carbs.remove"].mockRejectedValueOnce({ status: 500 });
        await open();

        await deleteButton.click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await page.getByRole("button", { name: "Cancel" }).click();

        await vi.waitFor(() => expect(toastSaid).toHaveBeenCalledOnce());
        expect(toastSaid.mock.calls[0][0]).toBe("Deleted 4 U");
      });

      it("stays open while it deletes", async () => {
        let answer = (_deleted: unknown) => {};
        commands["bolus.remove"].mockImplementationOnce(
          () => new Promise((resolve) => (answer = resolve))
        );
        const onClose = await open();

        await deleteButton.click();
        await vi.waitFor(() => expect(commands["bolus.remove"]).toHaveBeenCalledOnce());
        await userEvent.keyboard("{Escape}");
        expect(onClose).not.toHaveBeenCalled();

        answer({ success: true });
        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      });
    });

    describe("the app that uploaded it", () => {
      const dataSourceLabels = [
        { id: "loop", brandName: "Loop", appSignatures: ["loop"] },
        { id: "manual", kind: DataSourceKind.ManualEntry },
      ];
      const stillCounts = page.getByText("still counts a dose or carbs that you delete here.");

      it("is named as still counting the dose", async () => {
        pageState.data = { effectivePermissions: ["*"], dataSourceLabels };
        const uploaded: EntryRecord = {
          kind: "bolus",
          data: { ...bolus.data, device: "loop://iPhone" },
        };
        await render(EntryEditDialog, {
          open: true,
          entry: carbs,
          correlatedRecords: [uploaded],
          onClose: () => {},
        });

        await expect
          .element(page.getByText("Loop still counts a dose or carbs that you delete here."))
          .toBeVisible();
        await expect.element(deleteButton).toBeEnabled();
      });

      it.each<{ what: string; entry: EntryRecord }>([
        {
          what: "a person's bolus",
          entry: { kind: "bolus", data: { ...bolus.data, dataSource: "manual" } },
        },
        { what: "a bolus with no source", entry: bolus },
        {
          what: "an uploaded note",
          entry: { kind: "note", data: { ...note.data, dataSource: "loop" } },
        },
      ])("is not named for $what", async ({ entry }) => {
        pageState.data = { effectivePermissions: ["*"], dataSourceLabels };
        await render(EntryEditDialog, { open: true, entry, onClose: () => {} });

        await expect.element(deleteButton).toBeVisible();
        await expect.element(stillCounts).not.toBeInTheDocument();
      });
    });
  });

  it("stays open while it saves, and then updates the stored carbs", async () => {
    let answer = (_saved: { id: string }) => {};
    handlers["bolus.update"].mockImplementationOnce(
      () => new Promise((resolve) => (answer = resolve))
    );
    const onClose = vi.fn();
    await render(EntryEditDialog, {
      open: true,
      entry: { kind: "bolus", data: { id: id(1), mills: at, insulin: 2, correlationId: GROUP } },
      correlatedRecords: [
        { kind: "carbs", data: { id: id(2), mills: at, carbs: 30, correlationId: GROUP } },
      ],
      onClose,
    });

    await page.getByRole("button", { name: "Save changes" }).click();
    await vi.waitFor(() => expect(handlers["bolus.update"]).toHaveBeenCalledOnce());
    await userEvent.keyboard("{Escape}");
    expect(onClose).not.toHaveBeenCalled();

    answer({ id: id(1) });
    await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(handlers["carbs.update"]).toHaveBeenCalledOnce();
    expect(handlers["carbs.create"]).not.toHaveBeenCalled();
  });

  describe("a new section with no amount", () => {
    it("is not saved beside one that has an amount", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await page.getByLabelText("Insulin (U)").fill("2");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      expect(handlers["carbs.create"]).not.toHaveBeenCalled();
    });

    it.each([
      { insulin: "2", carbs: "0" },
      { insulin: "0", carbs: "30" },
    ])("is saved when a 0 is typed: $insulin U and $carbs g", async ({ insulin, carbs }) => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await page.getByLabelText("Insulin (U)").fill(insulin);
      await page.getByLabelText("Carbs (g)").fill(carbs);
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).toMatchObject({ insulin: Number(insulin) });
      expect(received("carbs.create")).toMatchObject({ carbs: Number(carbs) });
    });

    it("leaves nothing to save when no section has one", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await expect.element(saveButton()).toBeDisabled();
      await expect.element(page.getByText("Enter an amount to save.")).toBeVisible();
    });

    const typeAdvanced = async (label: string) => {
      await page.getByRole("button", { name: "Advanced" }).click();
      await page.getByLabelText(label).fill("2.5");
      await userEvent.tab();
    };
    it.each([
      { what: "a programmed amount", enter: () => typeAdvanced("Programmed (U)") },
      { what: "a delivered amount", enter: () => typeAdvanced("Delivered (U)") },
      {
        what: "another bolus type",
        enter: () => chooseBolusType("Square wave"),
        complete: () => page.getByLabelText("Duration (min)").fill("60"),
      },
    ])("holds the save and says why when it has $what", async ({ enter, complete }) => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });
      const reason = page.getByText(
        "Enter the insulin for this bolus. You cannot save it without an amount."
      );

      await page.getByLabelText("Carbs (g)").fill("30");
      await expect.element(saveButton()).toBeEnabled();
      await enter();

      await expect.element(reason).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();

      await page.getByLabelText("Insulin (U)").fill("2");
      await complete?.();
      await expect.element(reason).not.toBeInTheDocument();
      await expect.element(saveButton()).toBeEnabled();
    });
  });

  describe("foods linked to new carbs", () => {
    async function link(name: string, carbs: string) {
      await page.getByRole("button", { name: /^Add (a )?food/ }).click();
      const foods = page.getByRole("dialog", { name: "Add food" });
      await expect.element(foods).toBeVisible();
      await overlayFocused();
      await foods.getByPlaceholder("Search foods...").fill(name);
      await foods.getByRole("option", { name: "Log without saving food" }).click();
      await foods.getByLabelText("Carbs (g)").fill(carbs);
      await foods.getByRole("button", { name: "Log carbs" }).click();
      await expect.element(foods).not.toBeInTheDocument();
    }

    it("are all added to the record, without the one that was removed", async () => {
      handlers["carbs.create"].mockResolvedValueOnce({ id: id(2) });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await page.getByLabelText("Carbs (g)").fill("40");
      await link("Rice", "10");
      await link("Apple", "20");
      await link("Bread", "5");
      await expect.element(page.getByText("Attributed 35g")).toBeVisible();
      await expect.element(page.getByText("Unspecified 5g")).toBeVisible();

      document.querySelector("button svg.lucide-trash-2")!.closest("button")!.click();
      await expect.element(page.getByText("Rice")).not.toBeInTheDocument();
      await expect.element(page.getByText("Attributed 25g")).toBeVisible();
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(addCarbIntakeFood.mock.calls).toEqual([
        [{ id: id(2), request: expect.objectContaining({ note: "Apple", carbs: 20 }) }],
        [{ id: id(2), request: expect.objectContaining({ note: "Bread", carbs: 5 }) }],
      ]);
    });

    it("hold the save and say why while the carbs have no amount", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await page.getByLabelText("Insulin (U)").fill("2");
      await link("Rice", "10");

      await expect
        .element(
          page.getByText("Enter the carbs for these foods. You cannot save them without an amount.")
        )
        .toBeVisible();
      await expect.element(saveButton()).toBeDisabled();
    });
  });

  describe("a number the browser cannot read", () => {
    const unreadable = (label: string) =>
      page.getByText(`Nocturne cannot read the number in ${label}. Enter it again.`);

    it("holds the save and says why, beside carbs that are valid", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await page.getByLabelText("Carbs (g)").fill("30");
      await expect.element(saveButton()).toBeEnabled();
      await typeInto("Insulin (U)", "2e");

      await expect.element(saveButton()).toBeDisabled();
      await expect.element(unreadable("Insulin (U)")).not.toBeInTheDocument();

      await userEvent.tab();
      await expect.element(unreadable("Insulin (U)")).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();

      await page.getByLabelText("Insulin (U)").fill("2");
      await expect.element(unreadable("Insulin (U)")).not.toBeInTheDocument();
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).toMatchObject({ insulin: 2 });
      expect(received("carbs.create")).toMatchObject({ carbs: 30 });
    });

    it.each<{ entry: EntryRecord; label: string }>([
      { entry: { kind: "bolus", data: { id: id(1), insulin: 2 } }, label: "Insulin (U)" },
      { entry: { kind: "carbs", data: { id: id(2), carbs: 30 } }, label: "Carbs (g)" },
      { entry: { kind: "bgCheck", data: { id: id(3), glucose: 120 } }, label: "Glucose" },
      { entry: { kind: "basalInjection", data: { id: id(6), units: 10 } }, label: "Units (U)" },
    ])("holds the save of a stored $entry.kind", async ({ entry, label }) => {
      await render(EntryEditDialog, { open: true, entry, onClose: () => {} });
      const save = page.getByRole("button", { name: "Save changes" });
      await expect.element(save).toBeEnabled();

      await page.getByLabelText(label, { exact: true }).fill("");
      await typeInto(label, "-");
      await userEvent.tab();

      await expect.element(unreadable(label)).toBeVisible();
      await expect.element(save).toBeDisabled();
    });

    it("holds the save of a number out of range, but not of a stored one that nobody touched", async () => {
      const entry: EntryRecord = {
        kind: "bolus",
        data: { id: id(1), insulin: 2, unabsorbed: -0.3 },
      };
      await render(EntryEditDialog, { open: true, entry, onClose: () => {} });
      const save = page.getByRole("button", { name: "Save changes" });
      await page.getByRole("button", { name: "Advanced" }).click();
      await expect.element(page.getByLabelText("Unabsorbed (U)")).toHaveValue(-0.3);
      await expect.element(save).toBeEnabled();

      await page.getByLabelText("Insulin (U)").fill("-2");
      await userEvent.tab();
      await expect.element(page.getByText("Enter 0 or more in Insulin (U).")).toBeVisible();
      await expect.element(save).toBeDisabled();
    });

    it("no longer holds the save once its field is gone", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await enterMeal();
      await chooseBolusType("Square wave");
      await typeInto("Duration (min)", "3e");
      await userEvent.tab();
      await expect.element(unreadable("Duration (min)")).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();

      await chooseBolusType("Normal");
      await expect.element(unreadable("Duration (min)")).not.toBeInTheDocument();
      await expect.element(saveButton()).toBeEnabled();
    });
  });

  describe("a duration left from another bolus type", () => {
    it("does not hold the save of the carbs", async () => {
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await page.getByLabelText("Carbs (g)").fill("30");
      await chooseBolusType("Square wave");
      await page.getByLabelText("Duration (min)").fill("60");
      await expect.element(saveButton()).toBeDisabled();

      await chooseBolusType("Normal");
      await expect.element(saveButton()).toBeEnabled();
    });

    it("is not sent with a new Normal bolus", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await chooseBolusType("Square wave");
      await page.getByLabelText("Duration (min)").fill("60");
      await chooseBolusType("Normal");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).not.toHaveProperty("duration");
    });

    it("is not sent with the second save of a Normal bolus", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1) });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await chooseBolusType("Square wave");
      await page.getByLabelText("Duration (min)").fill("60");
      await chooseBolusType("Normal");
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText("Insulin (U)").fill("3");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update")).toMatchObject({ request: { insulin: 3 } });
      expect(received("bolus.update")).not.toHaveProperty("request.duration");
    });
  });

  it("offers for an injection the insulins of its own day", async () => {
    insulins.current = [
      { id: id(8), name: "Lantus", role: "Basal", isCurrent: false, endDate: "2026-03-10" },
    ];
    try {
      const data = { id: id(6), units: 10, mills: Date.parse("2026-03-10T12:00:00Z") };
      const entry: EntryRecord = { kind: "basalInjection", data };
      await render(EntryEditDialog, { open: true, entry, onClose: () => {} });

      await page.getByText("Select insulin...").click();
      await expect.element(page.getByRole("option", { name: "Lantus" })).toBeVisible();
    } finally {
      insulins.current = [];
    }
  });

  it("starts a new BG check in the unit the person reads", async () => {
    glucoseUnits.current = "mmol";
    try {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });
      await addSection("BG check");
      await page.getByLabelText("Glucose").fill("5.5");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bgCheck.create")).toMatchObject({ glucose: 5.5, units: "Mmol" });
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  describe("the parts of an extended bolus", () => {
    const atOnce = page.getByLabelText("Given at once (U)");
    const duration = page.getByLabelText("Duration (min)");

    it("hold the save of a new one until they are entered, and are sent", async () => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await page.getByLabelText("Insulin (U)").fill("5");
      await chooseBolusType("Dual wave");
      await duration.fill("120");
      await userEvent.tab();
      await expect.element(page.getByText(/Enter the insulin given at once/)).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();
      await atOnce.fill("2");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).toMatchObject({
        insulin: 5,
        bolusType: "Dual",
        duration: 120,
        immediateInsulin: 2,
      });
    });

    it.each(["Square wave", "Normal"])("send no split with a %s bolus", async (type) => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await chooseBolusType("Dual wave");
      await atOnce.fill("1");
      await duration.fill("60");
      await chooseBolusType(type);
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.create")).not.toHaveProperty("immediateInsulin");
    });

    it("can be filled in on a stored one that lacks them", async () => {
      const onClose = vi.fn();
      const entry: EntryRecord = {
        kind: "bolus",
        data: { id: id(1), mills: at, insulin: 5, bolusType: BolusType.Dual, duration: 60 },
      };
      await render(EntryEditDialog, { open: true, entry, onClose });
      const save = page.getByRole("button", { name: "Save changes" });

      await expect.element(save).toBeEnabled();
      await atOnce.fill("6");
      await expect.element(save).toBeDisabled();
      await atOnce.fill("2");
      await save.click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update")).toMatchObject({
        request: { insulin: 5, duration: 60, immediateInsulin: 2 },
      });
    });

    it("cannot be taken from a bolus saved a moment ago", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({
        id: id(1),
        duration: 60,
        immediateInsulin: 1,
      });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await enterMeal();
      await chooseBolusType("Dual wave");
      await atOnce.fill("1");
      await duration.fill("60");
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await atOnce.clear();
      await userEvent.tab();

      await expect.element(page.getByText(/You cannot remove it from this bolus/)).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();
    });
  });

  it.each([
    ["Device event", "deviceEvent", "Notes", { eventType: DeviceEventType.SiteChange }],
    ["BG check", "bgCheck", "Glucose", { units: "MgDl", glucoseType: "Finger" }],
  ] as const)(
    "sends what the fields of an added %s show with its second save",
    async (section, kind, field, shown) => {
      handlers[`${kind}.create`].mockResolvedValueOnce({ id: id(3) });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await addSection(section);
      await page.getByLabelText(field).fill("100");
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText(field).fill("110");
      await saveButton().click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received(`${kind}.update`)).toMatchObject({ request: shown });
    }
  );

  describe("the type of a stored bolus", () => {
    const reason = page.getByText("Nocturne cannot save a new type for a stored bolus.");

    it("is shown and cannot be changed, and its duration can", async () => {
      const onClose = vi.fn();
      const entry: EntryRecord = {
        kind: "bolus",
        data: { id: id(1), mills: at, insulin: 2, bolusType: BolusType.Square, duration: 60 },
      };
      await render(EntryEditDialog, { open: true, entry, onClose });

      await expect.element(page.getByLabelText("Bolus type")).toHaveTextContent("Square wave");
      await expect.element(page.getByLabelText("Bolus type")).toBeDisabled();
      await expect.element(reason).toBeVisible();

      await page.getByLabelText("Duration (min)").fill("90");
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received("bolus.update")).toMatchObject({ request: { duration: 90 } });
    });

    it("can be chosen until the bolus is stored", async () => {
      handlers["bolus.create"].mockResolvedValueOnce({ id: id(1) });
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await expect.element(page.getByLabelText("Bolus type")).toBeEnabled();
      await expect.element(reason).not.toBeInTheDocument();
      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await expect.element(page.getByLabelText("Bolus type")).toBeDisabled();
      await expect.element(reason).toBeVisible();
    });
  });

  describe("an edit of a stored record", () => {
    async function save(entry: EntryRecord, change: () => Promise<void> = async () => {}) {
      const onClose = vi.fn();
      // A copy, as the dialog keeps what it sent for the record it opened on.
      const opened = structuredClone(entry);
      await render(EntryEditDialog, { open: true, entry: opened, onClose });
      await change();
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      const { request } = received(`${entry.kind}.update`) as { request: Record<string, unknown> };
      return request;
    }

    /** The list of every field of a request but those the person changed. */
    const allBut = (kind: EntryCategoryId, ...changed: string[]): unknown =>
      expect.toSatisfy((unchanged: string[]) =>
        Object.keys(storedValues(kind)).every(
          (field) => unchanged.includes(field) !== changed.includes(field)
        )
      );

    it.each(ENTRY_KINDS)("posts every field of a %s that its request takes", async (kind) => {
      const { record, schema } = STORED_ENTRIES[kind];
      const request = await save(record);

      const kept: readonly string[] = NOT_SENT[kind];
      const taken = Object.keys(schema.shape).filter((field) => !kept.includes(field));
      expect(Object.keys(request).sort()).toEqual([...taken, "unchanged"].sort());
      expect(request).toEqual({ ...storedValues(kind), unchanged: allBut(kind) });
    });

    it("changes only the amount the person typed", async () => {
      const request = await save(STORED_ENTRIES.carbs.record, () =>
        page.getByLabelText("Carbs (g)").fill("45")
      );
      expect(request).toEqual({
        ...storedValues("carbs"),
        carbs: 45,
        unchanged: allBut("carbs", "carbs"),
      });
    });

    it("clears a field the person emptied, and only that one", async () => {
      const request = await save(STORED_ENTRIES.bolus.record, async () => {
        await page.getByRole("button", { name: "Advanced" }).click();
        await page.getByLabelText("Unabsorbed (U)").fill("");
      });
      const { unabsorbed: _cleared, ...rest } = storedValues("bolus");
      expect(request).toEqual({ ...rest, unchanged: allBut("bolus", "unabsorbed") });
    });

    const goes = page.getByText("insulin on board uses the action time in the profile");

    it("drops the stored insulin when the person names another one, and says so", async () => {
      const request = await save(STORED_ENTRIES.bolus.record, async () => {
        await page.getByRole("button", { name: "Advanced" }).click();
        await expect.element(goes).not.toBeInTheDocument();
        await page.getByLabelText("Insulin type").fill("Humalog");
        await expect.element(goes).toBeVisible();
      });
      const { patientInsulinId: _dropped, ...rest } = storedValues("bolus");
      expect(request).toEqual({
        ...rest,
        insulinType: "Humalog",
        unchanged: allBut("bolus", "insulinType", "patientInsulinId"),
      });
    });

    it("keeps the stored insulin when its name is spelled another way", async () => {
      const request = await save(STORED_ENTRIES.bolus.record, async () => {
        await page.getByRole("button", { name: "Advanced" }).click();
        await page.getByLabelText("Insulin type").fill("fiasp ");
        await expect.element(goes).not.toBeInTheDocument();
      });
      expect(request).toEqual({
        ...storedValues("bolus"),
        insulinType: "fiasp ",
        unchanged: allBut("bolus", "insulinType"),
      });
    });

    it("sends the insulin a first save stored with the second one", async () => {
      handlers["bolus.update"].mockResolvedValueOnce({
        id: STORED_ENTRIES.bolus.record.data.id,
        insulinType: "Humalog",
      });
      handlers["carbs.update"].mockRejectedValueOnce({ status: 500 });
      const onClose = vi.fn();
      await render(EntryEditDialog, {
        open: true,
        entry: STORED_ENTRIES.bolus.record,
        correlatedRecords: [STORED_ENTRIES.carbs.record],
        onClose,
      });
      await page.getByRole("button", { name: "Advanced" }).click();
      await page.getByLabelText("Insulin type").fill("Humalog");
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await page.getByLabelText("Unabsorbed (U)").fill("1");
      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      const { request } = received("bolus.update", 1) as { request: object };
      expect(request).toMatchObject({ insulinType: "Humalog", unabsorbed: 1 });
      expect(request).not.toHaveProperty("patientInsulinId");
    });
  });

  describe("the page refresh", () => {
    it("runs once, after the last section", async () => {
      const onClose = vi.fn();
      const refreshesTurnedOff = () =>
        updatedBy(createBolus).length + updatedBy(createCarbs).length;
      const before = refreshesTurnedOff();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      expect(refreshesTurnedOff() - before).toBe(2);
      expect(refreshAll.mock.invocationCallOrder[0]).toBeGreaterThan(
        handlers["carbs.create"].mock.invocationCallOrder[0]
      );
    });

    describe("after a partial save", () => {
      async function savePartly(onClose = () => {}) {
        handlers["bolus.create"].mockResolvedValueOnce({ id: id(1), correlationId: GROUP });
        handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
        const view = await render(EntryEditDialog, { open: true, entry: null, onClose });

        await enterMeal();
        await saveButton().click();
        await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
        await expect.element(saveButton()).toBeEnabled();
        expect(refreshAll).not.toHaveBeenCalled();
        return view;
      }

      it("waits while the dialog is open, and runs once after the second save", async () => {
        const onClose = vi.fn();
        await savePartly(onClose);
        await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(30);

        await saveButton().click();

        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
        expect(onClose).toHaveBeenCalledOnce();
        expect(handlers["bolus.create"]).toHaveBeenCalledOnce();
      });

      it.each([
        { way: "Cancel", close: () => page.getByRole("button", { name: "Cancel" }).click() },
        {
          way: "the close button",
          close: () => page.getByRole("button", { name: "Close", exact: true }).click(),
        },
        { way: "Escape", close: () => userEvent.keyboard("{Escape}") },
        { way: "Back", close: async () => back.press() },
      ])("runs once when $way closes the dialog", async ({ close }) => {
        const onClose = vi.fn();
        await savePartly(onClose);

        await close();

        await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      });

      it("runs once when the parent closes the dialog", async () => {
        const view = await savePartly();

        await view.rerender({ open: false });

        await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      });
    });

    it("does not hold the next entry when it never ends", async () => {
      refreshAll.mockReturnValueOnce(new Promise<void>(() => {}));
      const view = await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await enterMeal();
      await saveButton().click();
      await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

      await view.rerender({ open: false });
      await view.rerender({ open: true });
      await overlayFocused();
      await enterMeal();
      await expect.element(saveButton()).toBeEnabled();
      await saveButton().click();
      await vi.waitFor(() => expect(handlers["carbs.create"]).toHaveBeenCalledTimes(2));
    });

    it("does not run when nothing was saved", async () => {
      handlers["bolus.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await page.getByLabelText("Insulin (U)").fill("2");
      await saveButton().click();

      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await expect.element(saveButton()).toBeEnabled();
      expect(refreshAll).not.toHaveBeenCalled();
    });

    it("runs after a Cancel when the answer to a save was lost", async () => {
      handlers["bolus.create"].mockRejectedValueOnce(new TypeError("Failed to fetch"));
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await page.getByLabelText("Insulin (U)").fill("2");
      await saveButton().click();
      await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
      await expect.element(saveButton()).toBeEnabled();
      await page.getByRole("button", { name: "Cancel" }).click();

      await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
    });

    it("does not make a save fail when it fails", async () => {
      refreshAll.mockRejectedValueOnce(new Error("offline"));
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await enterMeal();
      await saveButton().click();

      await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
      expect(onClose).toHaveBeenCalledOnce();
      expect(toastError).not.toHaveBeenCalled();
    });
  });

  it("takes no change while it saves, and sends what was entered", async () => {
    let answer = (_saved: { id: string }) => {};
    handlers["bolus.create"].mockImplementationOnce(
      () => new Promise((resolve) => (answer = resolve))
    );
    const onClose = vi.fn();
    await render(EntryEditDialog, { open: true, entry: null, onClose });

    await enterMeal();
    const carbs = page.getByLabelText("Carbs (g)").element();
    expect(carbs.closest("[inert]")).toBeNull();
    await saveButton().click();

    await vi.waitFor(() => expect(handlers["bolus.create"]).toHaveBeenCalledOnce());
    const held = carbs.closest("[inert]");
    expect(held).not.toBeNull();
    expect(held?.querySelector("form")).toBeNull();

    answer({ id: id(1) });
    await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(received("bolus.create")).toMatchObject({ insulin: 2 });
    expect(received("carbs.create")).toMatchObject({ carbs: 30 });
  });

  describe("a cleared or missing amount", () => {
    const stored = page.getByText(
      "This record is stored with an amount. You cannot save it without one."
    );

    it("holds the second save of a section that was saved", async () => {
      handlers["carbs.create"].mockRejectedValueOnce({ status: 500 });
      await render(EntryEditDialog, { open: true, entry: null, onClose: () => {} });

      await enterMeal();
      await saveButton().click();
      await expect.element(page.getByText("Nocturne saved some of these sections.")).toBeVisible();
      await expect.element(saveButton()).toBeEnabled();

      await page.getByLabelText("Insulin (U)").fill("");
      await expect.element(saveButton()).toBeDisabled();
      await userEvent.tab();
      await expect.element(stored).toBeVisible();
      expect(handlers["bolus.update"]).not.toHaveBeenCalled();
    });

    it.each<{ entry: EntryRecord; label: string; field: string }>([
      {
        entry: { kind: "bolus", data: { id: id(1), insulin: 2 } },
        label: "Insulin (U)",
        field: "insulin",
      },
      {
        entry: { kind: "carbs", data: { id: id(2), carbs: 30 } },
        label: "Carbs (g)",
        field: "carbs",
      },
      {
        entry: { kind: "bgCheck", data: { id: id(3), glucose: 120 } },
        label: "Glucose",
        field: "glucose",
      },
      {
        entry: { kind: "basalInjection", data: { id: id(6), units: 10 } },
        label: "Units (U)",
        field: "units",
      },
    ])("holds the save of a stored $entry.kind, and a typed 0 does not", async (row) => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: row.entry, onClose });
      const save = page.getByRole("button", { name: "Save changes" });
      const amount = page.getByLabelText(row.label, { exact: true });

      await amount.fill("");
      await userEvent.tab();
      await expect.element(stored).toBeVisible();
      await expect.element(save).toBeDisabled();

      // The API takes an injection only above 0.
      const least = row.entry.kind === "basalInjection" ? 0.5 : 0;
      if (least > 0) {
        await amount.fill("0");
        await userEvent.tab();
        await expect
          .element(page.getByText("Enter more than 0 units for this injection."))
          .toBeVisible();
        await expect.element(save).toBeDisabled();
      }
      await amount.fill(String(least));
      await save.click();
      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(received(`${row.entry.kind}.update`)).toMatchObject({
        request: { [row.field]: least },
      });
    });

    it.each([
      {
        section: "BG check",
        label: "Glucose",
        reason: "Enter the glucose for this BG check. You cannot save it without a value.",
        handler: "bgCheck.create",
      },
      {
        section: "Long-acting",
        label: "Units (U)",
        reason: "Enter the units for this injection. You cannot save it without an amount.",
        handler: "basalInjection.create",
      },
    ])("holds the save of a new $section section", async ({ section, label, reason, handler }) => {
      const onClose = vi.fn();
      await render(EntryEditDialog, { open: true, entry: null, onClose });

      await page.getByLabelText("Insulin (U)").fill("2");
      await addSection(section);
      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(saveButton()).toBeDisabled();

      await page.getByLabelText(label, { exact: true }).fill("1");
      await saveButton().click();
      await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
      expect(handlers[handler]).toHaveBeenCalledOnce();
    });
  });
});
