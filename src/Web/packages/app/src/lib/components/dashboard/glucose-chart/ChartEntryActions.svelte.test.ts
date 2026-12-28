import { deferredQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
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
vi.mock("#lib/api/fresh-query.js", () => ({
  fresh: async <T>(value: T) => value,
}));

import { setListRead } from "#lib/test-stubs/test-realtime-store.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import type { EntryRef } from "./engine/nearby-entries";
import Harness from "./ChartEntryActionsHarness.test.svelte";

const refTo = ({ kind, data }: EntryRecord): EntryRef => ({ kind, id: data.id! });

describe("ChartEntryActions", () => {
  beforeEach(() => {
    readEntries.mockReset();
    lookup.mockReset().mockReturnValue(remoteQuery(() => ({ entry: first, correlated: [] })));
    toastError.mockReset();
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
      let editRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          findNearby: () => nearby.map(refTo),
          onready: (edit) => (editRecord = edit),
          onstore: (store) => {
            store.boluses = held ? [bolus.data] : [];
            store.carbIntakes = held ? [carbs.data] : [];
            store.basalInjections = held ? [injection.data] : [];
            setListRead(store, "basalInjections", "loaded");
            prepare(store);
          },
        },
      });
      await vi.waitFor(() => expect(editRecord).toBeDefined());
      await editRecord(id);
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
      let editRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          findNearby: () => [],
          onready: (edit) => (editRecord = edit),
          onstore: (store) => {
            store.boluses = [{ id: "b9", insulin: 9, mills: time.getTime() }];
            store.carbIntakes = [];
            store.basalInjections = [];
          },
        },
      });
      await vi.waitFor(() => expect(editRecord).toBeDefined());

      const late = editRecord("b1");
      await editRecord("b9");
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

    async function mount(inspection?: PointInspection) {
      let editRecord!: (id: string) => Promise<void>;
      await render(Harness, {
        props: {
          inspection,
          findNearby: () => [clicked, beside, held].map(refTo),
          onready: (edit) => (editRecord = edit),
          onstore: (store) => {
            store.boluses = [];
            store.carbIntakes = [held.data];
          },
        },
      });
      await vi.waitFor(() => expect(editRecord).toBeDefined());
      return editRecord;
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
      pageState.data = { effectivePermissions: ["treatments.readwrite"] };
    });
    afterEach(() => {
      pageState.data = {};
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
      const editRecord = await mount();

      const late = editRecord("b1");
      await vi.waitFor(() => expect(readEntries).toHaveBeenCalledOnce());
      await editRecord("c1");
      settle([beside]);
      await late;

      await expect.element(page.getByRole("dialog").getByLabelText("Carbs (g)")).toHaveValue(45);
      expect(rows()).toEqual([]);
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

    it("says in the dialog of a point that they cannot be read", async () => {
      readEntries.mockReturnValue(remoteQueryError({ status: 500 }));
      await mount(pickerAt());

      await expect.element(page.getByText(failure)).toBeVisible();
    });

    it("reads none for the dialog of a point that offers no entries", async () => {
      pageState.data = { effectivePermissions: ["treatments.read"] };
      await mount(pickerAt());

      await expect.element(page.getByRole("dialog")).toBeVisible();
      expect(readEntries).not.toHaveBeenCalled();
    });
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
    let editRecord!: (id: string) => Promise<void>;
    await render(Harness, {
      props: {
        inspection,
        findNearby: () => [first, second].map(refTo),
        onready: (edit) => (editRecord = edit),
      },
    });

    await expect.element(page.getByTestId("point-bg-check")).toBeVisible();

    await editRecord("b1");

    await expect.element(page.getByTestId("point-bg-check")).not.toBeInTheDocument();
    await expect.element(page.getByRole("dialog")).toBeVisible();
  });
});
