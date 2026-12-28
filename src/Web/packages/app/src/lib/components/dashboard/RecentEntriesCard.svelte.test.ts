import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { setGlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { awaitFirstReads, setListRead } from "#lib/test-stubs/test-realtime-store.js";
import Harness from "./RecentEntriesCardHarness.test.svelte";

const FAILED = "Could not load the glucose readings.";

describe("RecentEntriesCard", () => {
  afterEach(() => setGlucoseUnits("mg/dl"));

  it.each([
    ["mg/dl", /180\s+mg\/dL/, "+18"],
    ["mmol", /10\.0\s+mmol\/L/, "+1.0"],
  ] as const)("lists each value and its change in %s", async (units, value, change) => {
    setGlucoseUnits(units);
    await render(Harness, {
      entries: [{ _id: "a", type: "sgv", sgv: 180, delta: 18, mills: Date.now() }],
    });

    const row = page.getByRole("listitem");
    await expect.element(row).toMatchTextContent(value);
    await expect.element(row.getByText(change, { exact: true })).toBeVisible();
  });

  it("shows an error, not the empty state, when the first read of the readings failed", async () => {
    await render(Harness, { failed: true });

    await expect.element(page.getByRole("status")).toMatchTextContent(FAILED);
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);
  });

  it("shows the empty state only once the first read lands with no reading", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      onstore: (s) => {
        store = s;
        awaitFirstReads(s);
      },
    });

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);

    store.currentReadingLoaded = true;

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("shows the empty state of the readings it was given while the store still waits", async () => {
    await render(Harness, { entries: [], onstore: awaitFirstReads });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("says the readings are not available, not that there are none, when they are not shared", async () => {
    await render(Harness, { refused: true });

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    expect(page.getByRole("status").elements()).toHaveLength(0);
  });

  it("shows the empty state when the readings loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  it("shows the empty state of the readings it was given, whatever the store's read did", async () => {
    await render(Harness, { failed: true, entries: [] });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  it("lists LOW or HIGH, with no unit, for a reading past the sensor's range", async () => {
    await render(Harness, {
      entries: [
        { _id: "0", type: "sgv", sgv: 390, delta: -11, mills: Date.now() + 1 },
        {
          _id: "a",
          type: "sgv",
          sgv: 401,
          delta: 0,
          mills: Date.now(),
          direction: "Flat",
          outsideSensorRange: "Above",
        },
        {
          _id: "b",
          type: "sgv",
          sgv: 401,
          delta: 7,
          direction: "Flat",
          mills: Date.now() - 300_000,
        },
      ],
    });

    const rows = page.getByRole("listitem");
    await expect.element(rows.nth(1)).toMatchTextContent("HIGH");
    await expect.element(rows.nth(1)).not.toMatchTextContent(/401|mg\/dL/);
    await expect.element(rows.nth(2)).toMatchTextContent(/401\s+mg\/dL/);
    expect(rows.nth(1).element().querySelector("svg")).toBeNull();
    expect(rows.nth(2).element().querySelector("svg")).not.toBeNull();
    // No change to or from it, whatever the uploader sent.
    await expect.element(rows.nth(0)).toMatchTextContent("—");
    await expect.element(rows.nth(1)).toMatchTextContent("—");
    await expect.element(rows.nth(2)).toMatchTextContent("+7");
  });

  it("shows no change on the last row when the reading below the list was past the range", async () => {
    const entries = Array.from({ length: 6 }, (_, i) => ({
      _id: `r${i}`,
      type: "sgv",
      sgv: 390,
      delta: 3,
      mills: Date.now() - i * 300_000,
      ...(i === 5 ? { outsideSensorRange: "Above" } : {}),
    }));
    await render(Harness, { entries });

    const rows = page.getByRole("listitem");
    await expect.element(rows.nth(3)).toMatchTextContent("+3");
    await expect.element(rows.nth(4)).toMatchTextContent("—");
  });

  describe("with other entries among the sensor's readings", () => {
    const others = [
      { _id: "meter", type: "mbg", mbg: 150, mgdl: 150, mills: Date.now() - 60_000 },
      { _id: "calibration", type: "cal", mills: Date.now() - 120_000 },
      { _id: "empty", type: "sgv", mills: Date.now() - 180_000 },
    ];
    const reading = (n: number, change = {}) => ({
      _id: `r${n}`,
      type: "sgv",
      sgv: 100 + n,
      delta: 3,
      mills: Date.now() - (n + 1) * 300_000,
      ...change,
    });

    it("lists only the sensor's readings, as many as without the others", async () => {
      await render(Harness, {
        held: [...others, ...Array.from({ length: 6 }, (_, n) => reading(n))],
      });

      const rows = page.getByRole("listitem");
      await expect.element(rows.nth(4)).toMatchTextContent(/104\s+mg\/dL/);
      expect(rows.elements()).toHaveLength(5);
      await expect.element(rows.nth(0)).toMatchTextContent(/100\s+mg\/dL/);
    });

    it("shows no change after a reading past the sensor's range, with a meter reading between", async () => {
      await render(Harness, {
        entries: [reading(0), others[0], reading(1, { outsideSensorRange: "Above" })],
      });

      const rows = page.getByRole("listitem");
      await expect.element(rows.nth(1)).toMatchTextContent("HIGH");
      await expect.element(rows.nth(0)).toMatchTextContent("—");
    });

    it("shows the empty state when there are only others", async () => {
      await render(Harness, { held: others });

      await expect.element(page.getByText("No recent entries")).toBeVisible();
      expect(page.getByRole("listitem").elements()).toHaveLength(0);
    });
  });

  describe("while the readings have a gap", () => {
    const NOTICE = "Could not load all data.";
    const held = (count: number) =>
      Array.from({ length: count }, (_, i) => ({
        _id: `reading-${i}`,
        type: "sgv",
        sgv: 100 + i,
        mills: Date.now() - (i + 1) * 5 * 60_000,
      }));

    it("says so beside the readings it lists, until a read covers the gap", async () => {
      let store!: RealtimeStore;
      await render(Harness, { failed: true, held: held(5), onstore: (s) => (store = s) });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
      expect(page.getByRole("listitem").elements()).toHaveLength(5);

      setListRead(store, "glucose", "loaded");

      await vi.waitFor(() => expect(page.getByText(NOTICE).elements()).toHaveLength(0));
      expect(page.getByRole("listitem").elements()).toHaveLength(5);
    });

    it("says nothing when the gap ended before the oldest reading of a full list", async () => {
      await render(Harness, { failed: true, held: held(5), gapEndedMinutesAgo: 30 });

      await expect.element(page.getByRole("listitem").first()).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });

    it("says so for a list that is not full, whenever the gap ended", async () => {
      await render(Harness, { failed: true, held: held(4), gapEndedMinutesAgo: 30 });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
    });

    it("shows an error, not the empty state, with no reading, whenever the gap ended", async () => {
      await render(Harness, { failed: true, gapEndedMinutesAgo: 25 * 60 });

      await expect.element(page.getByText(FAILED)).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    });

    it("says nothing about the readings it was given", async () => {
      await render(Harness, { failed: true, entries: held(2) });

      await expect.element(page.getByRole("listitem").first()).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });
  });
});
