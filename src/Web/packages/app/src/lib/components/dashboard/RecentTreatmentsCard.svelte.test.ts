import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { awaitFirstReads, setListRead } from "#lib/test-stubs/test-realtime-store.js";
const lookup = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/entries.remote.js", () => ({ getEntryById: lookup }));
vi.mock("#lib/api/fresh-query.js", () => ({ fresh: async <T>(value: T) => value }));

import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import Harness from "./RecentTreatmentsCardHarness.test.svelte";

const FAILED = "Could not load the recent entries.";

describe("RecentTreatmentsCard", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["treatments.readwrite"] };
  });
  afterEach(() => {
    pageState.data = {};
  });

  it.each([
    [
      "carbs",
      { kind: "carbs", data: { id: "c1", mills: Date.now() - 60_000, carbs: 30 } },
      /30g carbs/,
    ],
    [
      "a note",
      { kind: "note", data: { id: "n1", mills: Date.now() - 60_000, text: "Ate late" } },
      /Ate late/,
    ],
  ] as const)(
    "opens the details of %s, with no edit, for a person who may only read",
    async (_kind, entry, said) => {
      pageState.data = { effectivePermissions: ["treatments.read"] };
      await render(Harness, { entries: [entry] });

      await page.getByRole("button", { name: said }).click();

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByText(said).first()).toBeVisible();
      expect(dialog.getByRole("button", { name: /Edit|Save|Delete/ }).elements()).toHaveLength(0);
    }
  );

  it("loads the entry dialog when a treatment row is first clicked", async () => {
    await render(Harness, {
      entries: [{ kind: "carbs", data: { id: "carb-1", mills: Date.now() - 60_000, carbs: 30 } }],
    });

    const dialog = page.getByRole("dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: /Carbs/ }).click();

    await expect.element(dialog.getByText("Edit entry")).toBeVisible();
  });

  it("opens a meal by its long-acting injection", async () => {
    const at = { mills: Date.now() - 60_000, correlationId: "meal" };
    await render(Harness, {
      boluses: [{ id: "b1", insulin: 4, ...at }],
      basalInjections: [{ id: "i1", units: 18, ...at }],
    });

    await page.getByRole("button", { name: /Long-acting injection/ }).click();

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByLabelText("Units (U)")).toHaveValue(18);
    await expect.element(dialog.getByLabelText("Insulin (U)")).toHaveValue(4);
  });

  it("reads the group of a clicked bolus from the server while the injections are unread", async () => {
    const at = { mills: Date.now() - 60_000, correlationId: "meal" };
    const bolus = { id: "b1", insulin: 4, ...at };
    lookup.mockReturnValue(
      remoteQuery(() => ({
        entry: { kind: "bolus", data: bolus },
        correlated: [{ kind: "basalInjection", data: { id: "i1", units: 18, ...at } }],
      }))
    );
    await render(Harness, { boluses: [bolus], failed: "basalInjections" });

    await page.getByRole("button", { name: /Insulin/ }).click();

    await expect.element(page.getByRole("dialog").getByLabelText("Units (U)")).toHaveValue(18);
  });

  it.each([
    "boluses",
    "carbIntakes",
    "bgChecks",
    "notes",
    "deviceEvents",
    "basalInjections",
  ] as const)(
    "shows an error, not the empty state, when the first read of the %s failed",
    async (failed) => {
      await render(Harness, { failed });

      await expect.element(page.getByText(FAILED)).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    }
  );

  it("shows the empty state only once the first read lands with no record", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      onstore: (s) => {
        store = s;
        awaitFirstReads(s);
      },
    });

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);

    store.isReady = true;

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("shows the empty state of the records it was given while the store still waits", async () => {
    await render(Harness, { entries: [], onstore: awaitFirstReads });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("shows the empty state when the records loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  describe("for a viewer who may not read every list", () => {
    const ALL = [
      "boluses",
      "carbIntakes",
      "bgChecks",
      "notes",
      "deviceEvents",
      "basalInjections",
    ] as const;
    const REFUSED = "Not available with your access";

    it.each([
      ["glucose", ["bgChecks"], "Insulin, Carbs, Notes, Device events, Long-acting injection"],
      [
        "treatments",
        ["boluses", "carbIntakes", "basalInjections"],
        "BG checks, Notes, Device events",
      ],
      ["devices", ["deviceEvents"], "Insulin, Carbs, BG checks, Notes, Long-acting injection"],
    ])("names what a share of only %s leaves out", async (_share, shared, names) => {
      await render(Harness, { refused: ALL.filter((list) => !shared.includes(list)) });

      await expect.element(page.getByText(`${REFUSED}: ${names}`, { exact: true })).toBeVisible();
      await expect.element(page.getByText("No recent entries")).toBeVisible();
    });

    it("says only that nothing is available when no list is shared, as with only reports", async () => {
      await render(Harness, { refused: ALL });

      await expect.element(page.getByText(REFUSED, { exact: true })).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    });

    it("names what is left out below the rows it lists", async () => {
      await render(Harness, {
        refused: ["bgChecks"],
        boluses: [{ id: "bolus-1", insulin: 2, mills: Date.now() - 60_000 }],
      });

      await expect.element(page.getByRole("listitem")).toBeVisible();
      await expect.element(page.getByText(`${REFUSED}: BG checks`)).toBeVisible();
    });
  });

  it("lists the entries it is given even when the store's read failed", async () => {
    await render(Harness, {
      failed: "carbIntakes",
      entries: [{ kind: "carbs", data: { id: "carb-1", mills: Date.now() - 60_000, carbs: 30 } }],
    });

    await expect.element(page.getByRole("button", { name: /Carbs/ })).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  describe("while a list has a gap", () => {
    const NOTICE = "Could not load all data.";
    const held = (count: number) =>
      Array.from({ length: count }, (_, i) => ({
        id: `bolus-${i}`,
        insulin: 1 + i,
        mills: Date.now() - (i + 1) * 10 * 60_000,
      }));
    const rows = () => page.getByRole("listitem");

    it.each([
      "boluses",
      "carbIntakes",
      "bgChecks",
      "notes",
      "deviceEvents",
      "basalInjections",
    ] as const)(
      "says so beside the rows it lists, until a read of the %s covers the gap",
      async (failed) => {
        let store!: RealtimeStore;
        await render(Harness, { failed, boluses: held(2), onstore: (s) => (store = s) });

        await expect.element(page.getByText(NOTICE)).toBeVisible();
        expect(rows().elements()).toHaveLength(2);

        setListRead(store, failed, "loaded");

        await vi.waitFor(() => expect(page.getByText(NOTICE).elements()).toHaveLength(0));
        expect(rows().elements()).toHaveLength(2);
      }
    );

    it("says nothing when the gap ended before the oldest row of a full list", async () => {
      await render(Harness, { failed: "carbIntakes", boluses: held(5), gapEndedMinutesAgo: 60 });

      await expect.element(rows().first()).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });

    it("shows an error, not the empty state, with no row, whenever the gap ended", async () => {
      await render(Harness, { failed: "carbIntakes", gapEndedMinutesAgo: 25 * 60 });

      await expect.element(page.getByText(FAILED)).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    });

    it("says so when the gap can hide a row of the day a short list covers", async () => {
      await render(Harness, { failed: "carbIntakes", boluses: held(2), gapEndedMinutesAgo: 60 });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
    });
  });
});
