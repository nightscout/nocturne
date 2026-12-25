import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { DataExclusionState, type OpenDataExclusion } from "#lib/api/index.js";
import { formatDateForInput } from "#lib/utils/formatting.js";

const calls = vi.hoisted(() => ({ end: vi.fn(), remove: vi.fn(), restore: vi.fn() }));

vi.mock("#lib/api/generated/erroneousReadings.generated.remote.js", () => ({
  endOpenExclusion: remoteCommand((input) => calls.end(input)),
  deleteOpenExclusion: remoteCommand((id) => calls.remove(id)),
}));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  restoreStateSpan: remoteCommand((id) => calls.restore(id)),
}));

import OpenExclusions from "./OpenExclusions.svelte";

const hour = 60 * 60_000;
/** A whole minute, as a datetime-local input holds it. */
const now = Math.floor(Date.now() / 60_000) * 60_000;
const start = now - 72 * hour;
const local = (mills: number) => formatDateForInput(new Date(mills).toISOString());

const open = (over: Partial<OpenDataExclusion> = {}): OpenDataExclusion => ({
  id: "open-1",
  startMills: start,
  state: DataExclusionState.UserMarked,
  copiedFromRemote: false,
  ...over,
});

const endInput = () => page.getByLabelText("End of the period");
const setAnEnd = () => page.getByRole("button", { name: /^Set an end for the period/ });
const save = () => page.getByRole("button", { name: "Save" });

describe("OpenExclusions", () => {
  beforeEach(() => {
    for (const fn of Object.values(calls)) fn.mockReset();
  });

  it("shows nothing when no period is open", async () => {
    await render(OpenExclusions, { exclusions: [], canChange: true, onChanged: () => {} });

    await expect.element(page.getByRole("heading")).not.toBeInTheDocument();
  });

  it("names each kind, and one that is not known as not known", async () => {
    await render(OpenExclusions, {
      exclusions: [
        open(),
        open({ id: "open-2", state: DataExclusionState.SensorError }),
        open({ id: "open-3", state: DataExclusionState.CompressionLow }),
        open({ id: "open-4", state: undefined }),
      ],
      canChange: true,
      onChanged: () => {},
    });

    for (const kind of [
      "Marked as not accurate",
      "Sensor error",
      "Compression low",
      "Reason not known",
    ])
      await expect.element(page.getByText(kind, { exact: true })).toBeVisible();
    await expect.element(page.getByText(/· No end$/).nth(3)).toBeVisible();
  });

  it("shows the periods with no buttons, and the permission a change needs, to a reader", async () => {
    await render(OpenExclusions, { exclusions: [open()], canChange: false, onChanged: () => {} });

    await expect.element(page.getByText(/· No end$/)).toBeVisible();
    await expect
      .element(page.getByText(/you must have the glucose.readwrite permission/))
      .toBeVisible();
    await expect.element(page.getByRole("button")).not.toBeInTheDocument();
  });

  it("says before a change that a copy from another site keeps its own end there", async () => {
    await render(OpenExclusions, {
      exclusions: [open({ copiedFromRemote: true })],
      canChange: true,
      onChanged: () => {},
    });

    await expect.element(page.getByText(/a copy from another Nocturne site/)).toBeVisible();
  });

  it("sets the end that a person enters", async () => {
    const onChanged = vi.fn();
    await render(OpenExclusions, { exclusions: [open()], canChange: true, onChanged });

    await setAnEnd().click();
    await expect.element(save()).toBeDisabled();
    await endInput().fill(local(now - hour));
    await save().click();

    await vi.waitFor(() =>
      expect(calls.end).toHaveBeenCalledWith({ id: "open-1", request: { endMills: now - hour } })
    );
    await vi.waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1));
    await expect.element(endInput()).not.toBeInTheDocument();
  });

  it.each([
    ["at the start", start, false, "The end must be after the start."],
    ["in the future", now + 2 * hour, false, "The end must not be after the current time."],
    [
      "before a limited caller's 24 hours",
      now - 48 * hour,
      true,
      /You can see the last 24 hours only/,
    ],
  ])("does not save an end %s, and says why", async (_, end, limitedToLastDay, reason) => {
    await render(OpenExclusions, {
      exclusions: [open()],
      canChange: true,
      limitedToLastDay,
      onChanged: () => {},
    });

    await setAnEnd().click();
    await endInput().fill(local(end));

    await expect.element(page.getByText(reason)).toBeVisible();
    await expect.element(save()).toBeDisabled();
    expect(calls.end).not.toHaveBeenCalled();
  });

  it("keeps the form open and reads the list again when the API refuses the end", async () => {
    calls.end.mockRejectedValue(new Error("refused"));
    const onChanged = vi.fn();
    await render(OpenExclusions, { exclusions: [open()], canChange: true, onChanged });

    await setAnEnd().click();
    await endInput().fill(local(now - hour));
    await save().click();

    await vi.waitFor(() => expect(calls.end).toHaveBeenCalled());
    await expect.element(save()).toBeEnabled();
    expect(onChanged).toHaveBeenCalledOnce();
  });
});
