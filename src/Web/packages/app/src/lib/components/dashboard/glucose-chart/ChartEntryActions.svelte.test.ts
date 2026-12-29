import {
  createQueryResource,
  deferredQuery,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { flushSync } from "svelte";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { DeviceEventType, type DeviceEvent } from "#lib/api/index.js";
import type { PointInspection } from "./engine/point-inspection.svelte";

const lookup = vi.hoisted(() => vi.fn());
const readEntries = vi.hoisted(() => vi.fn());
const toastError = vi.hoisted(() => vi.fn());
vi.mock("svelte-sonner", () => ({ toast: { error: toastError } }));

const time = new Date();
const first: EntryRecord = {
  kind: "bolus",
  data: { id: "b1", mills: time.getTime(), insulin: 1 },
};
const second: EntryRecord = {
  kind: "bolus",
  data: { id: "b2", mills: time.getTime(), insulin: 2 },
};

vi.mock("#lib/api/entries.remote.js", () => ({
  getEntryById: lookup,
  getEntries: readEntries,
}));

import { setListRead } from "#lib/test-stubs/test-realtime-store.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import type { EntryRef } from "./engine/nearby-entries";
import Harness from "./ChartEntryActionsHarness.test.svelte";

const refTo = ({ kind, data }: EntryRecord): EntryRef => ({ kind, id: data.id! });

describe("ChartEntryActions", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["treatments.readwrite"] };
    readEntries.mockReset();
    lookup.mockReset().mockReturnValue(remoteQuery(() => ({ entry: first, correlated: [] })));
    toastError.mockReset();
  });

  afterEach(() => {
    pageState.data = {};
  });

  describe("a click on one part of a meal", () => {
    const at = { mills: time.getTime(), correlationId: "meal" };
    const bolus = { kind: "bolus" as const, data: { id: "b1", insulin: 4, ...at } };
    const carbs = { kind: "carbs" as const, data: { id: "c1", carbs: 45, ...at } };
    const injection = { kind: "basalInjection" as const, data: { id: "i1", units: 18, ...at } };
    const meal: EntryRecord[] = [bolus, carbs, injection];

    async function click(
      id: string,
      held: boolean,
      {
        prepare = () => {},
        nearby = [],
      }: { prepare?: (store: RealtimeStore) => void; nearby?: EntryRecord[] } = {}
    ) {
      let openRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          findNearby: () => nearby.map(refTo),
          onready: (open) => (openRecord = open),
          onstore: (store) => {
            store.boluses = held ? [bolus.data] : [];
            store.carbIntakes = held ? [carbs.data] : [];
            store.basalInjections = held ? [injection.data] : [];
            setListRead(store, "basalInjections", "loaded");
            prepare(store);
          },
        },
      });
      await vi.waitFor(() => expect(openRecord).toBeDefined());
      await openRecord(id);
    }

    async function expectWholeMeal() {
      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByLabelText("Insulin (U)")).toHaveValue(4);
      await expect.element(dialog.getByLabelText("Carbs (g)")).toHaveValue(45);
      await expect.element(dialog.getByLabelText("Units (U)")).toHaveValue(18);
    }

    it.each(["b1", "c1", "i1"])("opens all of it by %s, from the store", async (id) => {
      await click(id, true);

      await expectWholeMeal();
      expect(lookup).not.toHaveBeenCalled();
    });

    it.each(["b1", "c1", "i1"])("opens all of it by %s, older than the store", async (id) => {
      const entry = meal.find(({ data }) => data.id === id)!;
      lookup.mockReturnValue(
        remoteQuery(() => ({ entry, correlated: meal.filter((part) => part !== entry) }))
      );

      await click(id, false);

      await expectWholeMeal();
      expect(lookup).toHaveBeenCalledWith({ id });
    });

    const served = (entry: EntryRecord) =>
      lookup.mockReturnValue(
        remoteQuery(() => ({ entry, correlated: meal.filter((part) => part !== entry) }))
      );
    const injectionsUnread = (store: RealtimeStore) => {
      store.basalInjections = [];
      setListRead(store, "basalInjections", "failed");
    };

    it("opens all of it from the server while the store's read of the injections failed", async () => {
      served(bolus);

      await click("b1", true, { prepare: injectionsUnread });

      await expectWholeMeal();
    });

    it("opens all of it for a pick from the list too, while that read failed", async () => {
      served(bolus);
      await click("b1", true, { prepare: injectionsUnread, nearby: [bolus, carbs] });
      lookup.mockClear();

      await page
        .getByRole("dialog")
        .getByRole("button", { name: /Insulin/ })
        .click();

      await expectWholeMeal();
      expect(lookup).toHaveBeenCalledOnce();
    });

    it("lists the clicked injection beside the parts the store holds", async () => {
      served(injection);

      await click("i1", true, { prepare: injectionsUnread, nearby: [bolus, carbs] });

      const pick = page.getByRole("dialog").getByRole("button", { name: /Long-acting/ });
      await expect.element(pick).toBeVisible();
    });

    it("drops a late answer once another entry was opened", async () => {
      const { query, settle } = deferredQuery();
      lookup.mockReturnValue(query);
      let openRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          findNearby: () => [],
          onready: (open) => (openRecord = open),
          onstore: (store) => {
            store.boluses = [{ id: "b9", insulin: 9, mills: time.getTime() }];
            store.carbIntakes = [];
            store.basalInjections = [];
          },
        },
      });
      await vi.waitFor(() => expect(openRecord).toBeDefined());

      const late = openRecord("b1");
      await openRecord("b9");
      settle({ entry: bolus, correlated: [] });
      await late;

      const insulin = page.getByRole("dialog").getByLabelText("Insulin (U)");
      await expect.element(insulin).toHaveValue(9);
    });

    it("says that it found nothing, with no advice to try again", async () => {
      lookup.mockReturnValue(remoteQuery(() => null));

      await click("gone", false);

      expect(toastError.mock.calls).toEqual([["Could not find this entry."]]);
      expect(page.getByRole("dialog").elements()).toHaveLength(0);
    });

    it("says so, and opens nothing, when the meal cannot be read", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      lookup.mockReturnValue(remoteQueryError({ status: 500 }));

      await click("b1", false);

      expect(toastError).toHaveBeenCalledWith("Could not load this entry. Try again.");
      expect(page.getByRole("dialog").elements()).toHaveLength(0);
      vi.mocked(console.error).mockRestore();
    });
  });

  describe("near entries that the store does not hold", () => {
    const mills = time.getTime() - 30 * 60 * 60 * 1000;
    const older = (id: string, insulin: number): EntryRecord => ({
      kind: "bolus",
      data: { id, mills, insulin },
    });
    const clicked = older("b1", 1.5);
    const beside = older("b2", 2.5);
    const held: EntryRecord = { kind: "carbs", data: { id: "c1", mills, carbs: 45 } };
    const failure = "Could not load all the entries near this time. Try again.";

    let live!: RealtimeStore;

    async function mount(inspection?: PointInspection) {
      let openRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          inspection,
          findNearby: () => [clicked, beside, held].map(refTo),
          onready: (open) => (openRecord = open),
          onstore: (store) => {
            live = store;
            store.boluses = [];
            store.carbIntakes = [held.data];
          },
        },
      });
      await vi.waitFor(() => expect(openRecord).toBeDefined());
      return openRecord;
    }

    const rows = () =>
      page
        .getByRole("dialog")
        .getByRole("listitem")
        .elements()
        .map((row) => /[\d.]+(?=U|g)/.exec(row.textContent ?? "")?.[0]);

    const pickerAt = () =>
      ({
        timestamp: new Date(mills),
        activeDialog: "picker",
        pickerOptions: [],
        bgCheckSummary: null,
        close: vi.fn(),
      }) as unknown as PointInspection;

    beforeEach(() => {
      lookup.mockReturnValue(remoteQuery(() => ({ entry: clicked, correlated: [] })));
    });

    it("lists them beside the marker that was clicked, and reads only those", async () => {
      readEntries.mockReturnValue(remoteQuery(() => [beside]));

      await (
        await mount()
      )("b1");

      await vi.waitFor(() => expect(rows()).toEqual(["1.50", "2.50", "45"]));
      expect(readEntries.mock.calls).toEqual([[{ refs: [refTo(beside)] }]]);
    });

    it("lists the marker that was clicked, and says so, when the others cannot be read", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      readEntries.mockReturnValue(remoteQueryError({ status: 500 }));

      await (
        await mount()
      )("b1");

      await expect.element(page.getByText(failure)).toBeVisible();
      expect(rows()).toEqual(["1.50", "45"]);
      vi.mocked(console.error).mockRestore();
    });

    it("drops them once another entry was opened", async () => {
      const { query, settle } = deferredQuery<EntryRecord[]>();
      readEntries.mockReturnValueOnce(query).mockReturnValue(remoteQuery(() => []));
      const openRecord = await mount();

      const late = openRecord("b1");
      await vi.waitFor(() => expect(readEntries).toHaveBeenCalledOnce());
      await openRecord("c1");
      settle([beside]);
      await late;

      await expect.element(page.getByRole("dialog").getByLabelText("Carbs (g)")).toHaveValue(45);
      expect(rows()).toEqual([]);
    });

    it.each(["Cancel", "Glucose"])("opens nothing for a pick after %s", async (name) => {
      const inspection = {
        ...pickerAt(),
        pickerOptions: [{ type: "glucose", label: "Glucose", preview: "" }],
        selectDialog: vi.fn(),
      } as unknown as PointInspection;
      readEntries.mockReturnValue(remoteQuery(() => [clicked, beside]));
      const { query, settle } = deferredQuery();
      lookup.mockReturnValue(query);
      await mount(inspection);
      const dialog = page.getByRole("dialog");

      await dialog.getByRole("button", { name: /2\.50U/ }).click();
      await vi.waitFor(() => expect(lookup).toHaveBeenCalledWith({ id: "b2" }));
      await dialog.getByRole("button", { name }).click();
      settle({ entry: beside, correlated: [] });

      await new Promise((resolve) => setTimeout(resolve, 100));
      expect(page.getByLabelText("Insulin (U)").elements()).toHaveLength(0);
    });

    it("drops them once a point was clicked", async () => {
      const { query, settle } = deferredQuery<EntryRecord[]>();
      readEntries.mockReturnValue(query);
      const inspection = { ...pickerAt(), timestamp: null as Date | null, activeDialog: null };
      const openRecord = await mount(inspection as unknown as PointInspection);

      const late = openRecord("b1");
      await vi.waitFor(() => expect(readEntries).toHaveBeenCalledOnce());
      inspection.timestamp = new Date(mills);
      settle([beside]);
      await late;

      expect(page.getByRole("dialog").elements()).toHaveLength(0);
    });

    it("lists them in the dialog of a point, once they are read", async () => {
      const { query, settle } = deferredQuery<EntryRecord[]>();
      readEntries.mockReturnValue(query);
      await mount(pickerAt());

      await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
      expect(rows()).toEqual(["45"]);
      settle([beside, clicked]);

      await vi.waitFor(() => expect(rows()).toEqual(["1.50", "2.50", "45"]));
      await expect.element(page.getByRole("status", { name: "Loading" })).not.toBeInTheDocument();
      expect(readEntries).toHaveBeenCalledWith({ refs: [clicked, beside].map(refTo) });
    });

    it("does not read them again when the store takes a new record", async () => {
      readEntries.mockReturnValue(remoteQuery(() => [clicked, beside]));
      await mount(pickerAt());
      await vi.waitFor(() => expect(rows()).toEqual(["1.50", "2.50", "45"]));

      live.boluses = [{ id: "b9", mills: time.getTime(), insulin: 9 }];
      flushSync();

      expect(readEntries).toHaveBeenCalledOnce();
    });

    it("reads them again for each point that is opened, after a failure too", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      // One query for every call, as SvelteKit gives for the same argument.
      const answers = [
        Promise.reject({ status: 500 }),
        ...[5, 2].map(async (insulin) => [clicked, older("b2", insulin)]),
      ];
      const answer = vi.fn(() => answers.shift()!);
      readEntries.mockReturnValue(createQueryResource(answer));
      const inspection = $state(pickerAt()) as {
        -readonly [K in keyof PointInspection]: PointInspection[K];
      };
      await mount(inspection);
      await expect.element(page.getByText(failure)).toBeVisible();

      for (const insulin of [5, 2]) {
        inspection.activeDialog = null;
        inspection.timestamp = null;
        flushSync();
        inspection.timestamp = new Date(mills);
        inspection.activeDialog = "picker";

        await vi.waitFor(() => expect(rows()).toEqual(["1.50", `${insulin}.00`, "45"]));
      }
      expect(page.getByText(failure).elements()).toHaveLength(0);
      vi.mocked(console.error).mockRestore();
    });

    it("says in the dialog of a point that they cannot be read", async () => {
      readEntries.mockReturnValue(remoteQueryError({ status: 500 }));
      await mount(pickerAt());

      await expect.element(page.getByText(failure)).toBeVisible();
    });

    it("lists them in the dialog of a point to a person who may only read, with no way to log one", async () => {
      pageState.data = { effectivePermissions: ["treatments.read"] };
      readEntries.mockReturnValue(remoteQuery(() => [clicked, beside]));
      await mount(pickerAt());

      await vi.waitFor(() => expect(rows()).toEqual(["1.50", "2.50", "45"]));
      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("Select an entry.", { exact: true })).toBeVisible();
      expect(dialog.getByRole("button", { name: "Log event" }).elements()).toHaveLength(0);
    });
  });

  describe("for a person who may not change the kind of the entry", () => {
    const at = { mills: time.getTime() };
    const bolus: EntryRecord = { kind: "bolus", data: { id: "b1", insulin: 4, ...at } };
    const site: EntryRecord = {
      kind: "deviceEvent",
      data: { id: "d1", eventType: DeviceEventType.SiteChange, ...at },
    };

    async function openRecord(id: string, permissions: string[], nearby: EntryRecord[] = []) {
      pageState.data = { effectivePermissions: permissions };
      const inspectEntry = vi.fn();
      let openRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          inspection: {
            timestamp: null,
            activeDialog: null,
            pickerOptions: [],
            bgCheckSummary: null,
            inspectEntry,
            close: vi.fn(),
          } as unknown as PointInspection,
          findNearby: () => nearby.map(refTo),
          onready: (open) => (openRecord = open),
          onstore: (store) => {
            store.boluses = [bolus.data];
            store.carbIntakes = [];
            store.basalInjections = [];
            store.deviceEvents = [site.data as DeviceEvent];
          },
        },
      });
      await vi.waitFor(() => expect(openRecord).toBeDefined());
      await openRecord(id);
      return inspectEntry;
    }

    it.each([
      ["b1", "a read-only member", ["treatments.read", "devices.read"], bolus],
      ["d1", "a person who may change only doses", ["treatments.readwrite"], site],
      ["b1", "a person who may change only devices", ["devices.readwrite"], bolus],
    ])("opens the details of %s, and no form, for %s", async (id, _who, permissions, entry) => {
      const inspectEntry = await openRecord(id, permissions);

      expect(inspectEntry.mock.calls).toEqual([[{ entry, correlated: [] }, time]]);
      expect(page.getByRole("dialog").elements()).toHaveLength(0);
    });

    it.each([
      ["every one of them", "treatments.read"],
      ["one of them", "treatments.readwrite"],
    ])("lists entries to see, not to edit, when %s is closed to edits", async (_, permission) => {
      const inspectEntry = await openRecord("b1", [permission], [site]);

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText("Select an entry.", { exact: true })).toBeVisible();
      await dialog.getByRole("button", { name: /Device event/ }).click();

      await expect
        .poll(() => inspectEntry.mock.calls)
        .toEqual([[{ entry: site, correlated: [] }, time]]);
      await expect.element(dialog).not.toBeInTheDocument();
    });
  });

  it("lists what is near the marker, and not what is near the start of its meal", async () => {
    const meal: EntryRecord = {
      kind: "carbs",
      data: { id: "c1", carbs: 45, mills: time.getTime() },
    };
    const eatenAt = new Date(time.getTime() + 60 * 60 * 1000);
    let openRecord!: (id: string, time: Date) => Promise<void>;
    await render(Harness, {
      props: {
        findNearby: (at) => [refTo(at.getTime() === eatenAt.getTime() ? second : first)],
        onready: (open) => (openRecord = open),
        onstore: (store) => {
          store.boluses = [first.data, second.data];
          store.carbIntakes = [meal.data];
        },
      },
    });
    await vi.waitFor(() => expect(openRecord).toBeDefined());

    await openRecord("c1", eatenAt);

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /45g/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /2\.00U/ })).toBeVisible();
    expect(dialog.getByRole("listitem").elements()).toHaveLength(2);
  });

  it("leaves the fingerstick reading out of the list a marker click opens", async () => {
    const inspection = {
      timestamp: time,
      activeDialog: "picker",
      pickerOptions: [],
      bgCheckSummary: "126 mg/dL",
      close: vi.fn(),
    } as unknown as PointInspection;
    readEntries.mockReturnValue(remoteQuery(() => [first, second]));
    let openRecord!: (id: string) => Promise<void>;
    await render(Harness, {
      props: {
        inspection,
        findNearby: () => [first, second].map(refTo),
        onready: (open) => (openRecord = open),
      },
    });

    await expect.element(page.getByTestId("point-bg-check")).toBeVisible();

    await openRecord("b1");

    await expect.element(page.getByTestId("point-bg-check")).not.toBeInTheDocument();
    await expect.element(page.getByRole("dialog")).toBeVisible();
  });
});
