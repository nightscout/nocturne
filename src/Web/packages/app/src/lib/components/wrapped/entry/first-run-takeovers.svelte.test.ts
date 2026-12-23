import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { MigrationJobStatus } from "@nocturne/api-client";
import type { ImportWatcher } from "#lib/migration/background-import.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const remote = vi.hoisted(() => ({ marks: [] as unknown[] }));

vi.mock("#lib/utils/when-idle.js", () => ({
  whenIdle: (callback: () => void) => {
    queueMicrotask(callback);
    return () => {};
  },
}));

vi.mock("#lib/api/generated/wrappeds.generated.remote.js", () => ({
  getAvailability: () =>
    remoteQuery(() => ({
      available: true,
      year: 2026,
      final: false,
      opensOn: "2026-12-01",
      closesOn: "2027-01-31",
    })),
}));

vi.mock("#lib/api/generated/coachMarks.generated.remote.js", () => ({
  getAll: () => remoteQuery(() => remote.marks),
  updateStatus: async () => {},
}));

import Harness from "./FirstRunTakeoverHarness.test.svelte";

const wrapped = () => page.getByRole("dialog", { name: "Your year in review is ready" });
const tour = () => page.getByRole("dialog", { name: "Your glucose, live" });
const importNotice = () => page.getByTestId("import-in-background-notice");
const toSee = () => page.getByTestId("to-see");

type Owner = "wrapped" | "tour" | "page";

interface Sample {
  wrapped: boolean;
  tour: boolean;
  focus: Owner;
}

/** Which takeover is on screen and which one holds focus, every animation frame, until stopped. */
function watchTakeovers() {
  const samples: Sample[] = [];
  let frame = 0;
  const sample = () => {
    const wrappedEl = wrapped().query();
    const tourEl = tour().query();
    const active = document.activeElement;
    samples.push({
      wrapped: wrappedEl !== null,
      tour: tourEl !== null,
      focus: wrappedEl?.contains(active) ? "wrapped" : tourEl?.contains(active) ? "tour" : "page",
    });
    frame = requestAnimationFrame(sample);
  };
  frame = requestAnimationFrame(sample);
  return {
    samples,
    stop: () => cancelAnimationFrame(frame),
    /** Each change of focus owner into a takeover, in order. */
    focusMoves: () =>
      samples
        .map((s) => s.focus)
        .filter((owner, i, all) => owner !== "page" && owner !== all[i - 1]),
  };
}

const wait = (ms: number) => new Promise((done) => setTimeout(done, ms));

/** An import the shell is following, as `createImportWatcher` reports it, settable by the test. */
function followedImport() {
  const watcher = $state({
    status: { progressPercentage: 12 } as MigrationJobStatus | undefined,
    following: true,
    acknowledged: false,
    start: () => () => {},
    acknowledge() {
      watcher.acknowledged = true;
    },
  });
  return watcher;
}

beforeEach(() => {
  remote.marks = [];
  sessionStorage.clear();
});

describe("first-run takeovers on a new site with imported history", () => {
  it("shows the tour first and keeps the year in review closed while the tour is on screen", async () => {
    // The import keeps the API busy, so the stored coach marks arrive after the year in review
    // has asked whether it is open.
    const watch = watchTakeovers();
    await render(Harness, { marksDelayMs: 1500 });

    await expect.element(tour(), { timeout: 5000 }).toBeVisible();
    await wait(1000);
    watch.stop();

    const first = watch.samples.find((s) => s.wrapped || s.tour);
    expect
      .soft(first, "the first takeover on screen")
      .toMatchObject({ tour: true, wrapped: false });
    expect
      .soft(
        watch.samples.filter((s) => s.wrapped && s.tour).length,
        "frames with both takeovers on screen"
      )
      .toBe(0);
    expect.soft(watch.focusMoves(), "focus moves into a takeover").toEqual(["tour"]);
  });

  it("puts the year in review in the tray once the tour ends, and gives focus back to the page", async () => {
    await render(Harness);
    await expect.element(tour(), { timeout: 5000 }).toBeVisible();

    await tour().getByRole("button", { name: "Dismiss" }).click();

    await expect.element(tour()).not.toBeInTheDocument();
    await expect.element(toSee()).toMatchTextContent("Your year in review is ready");
    await expect.poll(() => document.activeElement?.id).toBe("main-content");
    await wait(2000);
    await expect.element(wrapped()).not.toBeInTheDocument();
  });

  it("opens nothing over the import notice, and the year in review not while the import runs", async () => {
    const watcher = followedImport();
    await render(Harness, { importWatcher: watcher as unknown as ImportWatcher });

    await expect.element(importNotice()).toBeVisible();
    await wait(1500);
    await expect.element(tour()).not.toBeInTheDocument();
    await expect.element(wrapped()).not.toBeInTheDocument();

    await page.getByRole("button", { name: "Continue to Nocturne" }).click();

    await expect.element(tour(), { timeout: 5000 }).toBeVisible();
    await tour().getByRole("button", { name: "Dismiss" }).click();
    await wait(500);
    await expect.element(toSee()).toMatchTextContent("");

    watcher.status = undefined;
    watcher.following = false;

    await expect.element(toSee()).toMatchTextContent("Your year in review is ready");
    await expect.element(wrapped()).not.toBeInTheDocument();
  });
});
