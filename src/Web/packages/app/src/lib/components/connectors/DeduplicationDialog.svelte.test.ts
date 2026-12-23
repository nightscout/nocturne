import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { DeduplicationJobState } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  start: vi.fn(),
  status: vi.fn(),
  current: vi.fn(),
  cancel: vi.fn(),
}));

vi.mock("#lib/api/generated/deduplications.generated.remote.js", async () => {
  const { createQueryResource } = await import("#lib/test-stubs/remote-resource.js");
  return {
    startDeduplicationJob: () => mocks.start(),
    getJobStatus: (id: string) => createQueryResource(async () => mocks.status(id)),
    getCurrentJobStatus: () => createQueryResource(async () => mocks.current()),
    cancelJob: (id: string) => mocks.cancel(id),
  };
});

import DeduplicationDialog from "./DeduplicationDialog.svelte";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";
import { words } from "#lib/test-utils/words.js";

const mockRun = (run: unknown) => mocks.current.mockResolvedValue({ run });

const polls = () => mocks.status.mock.calls.length;

async function startJob() {
  const screen = await render(DeduplicationDialog, { props: { open: true } });
  await page.getByRole("button", { name: "Start deduplication" }).click();
  await expect.element(page.getByText("Running deduplication...")).toBeVisible();
  return screen;
}

describe("DeduplicationDialog polling the job", () => {
  beforeEach(() => {
    mocks.start.mockReset();
    mocks.start.mockResolvedValue({ jobId: "job-1" });
    mocks.status.mockReset();
    mocks.status.mockResolvedValue({ state: DeduplicationJobState.Running });
    mocks.current.mockReset();
    mockRun(null);
    mocks.cancel.mockReset();
    mocks.cancel.mockResolvedValue({ cancelled: true });
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabHidden(false);
  });

  it("reads the job's status every two seconds from the moment it starts", async () => {
    await startJob();
    expect(polls()).toBe(0);

    await vi.advanceTimersByTimeAsync(2_000);
    expect(polls()).toBe(1);
    expect(mocks.status).toHaveBeenCalledWith("job-1");
    await vi.advanceTimersByTimeAsync(4_000);
    expect(polls()).toBe(3);
  });

  it("reads nothing before a job has started", async () => {
    await render(DeduplicationDialog, { props: { open: true } });

    await vi.advanceTimersByTimeAsync(60_000);

    expect(polls()).toBe(0);
  });

  it("stops reading the status while the tab is hidden, and reads it as soon as the tab is shown", async () => {
    await startJob();

    changeTabVisibility(true);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(polls()).toBe(0);

    changeTabVisibility(false);
    await expect.poll(polls).toBe(1);
  });

  it("stops reading the status once it is gone", async () => {
    const screen = await startJob();

    await screen.unmount();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(polls()).toBe(0);
  });

  it.each([
    DeduplicationJobState.Completed,
    DeduplicationJobState.Failed,
    DeduplicationJobState.Cancelled,
  ])("stops reading the status once the job is %s", async (state) => {
    mocks.status.mockResolvedValue({ state, result: { success: false } });
    await startJob();

    await vi.advanceTimersByTimeAsync(2_000);
    await expect.poll(polls).toBe(1);
    await vi.advanceTimersByTimeAsync(60_000);

    expect(polls()).toBe(1);
  });

  it("shows one fixed sentence for a failed run and never text the server wrote", async () => {
    mocks.status.mockResolvedValue({
      state: DeduplicationJobState.Failed,
      result: { success: false, errorMessage: "ERROR: deadlock detected (SqlState 40P01)" },
    });
    await startJob();

    await vi.advanceTimersByTimeAsync(2_000);

    await expect.element(page.getByText("The deduplication job failed. Try again.")).toBeVisible();
    expect(document.body.textContent).not.toContain("deadlock");
  });

  it("keeps following a canceled run until it ends canceled", async () => {
    await startJob();

    await page.getByRole("button", { name: "Cancel job" }).click();

    expect(mocks.cancel).toHaveBeenCalledWith("job-1");
    await expect.element(page.getByText("Running deduplication...")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Canceling..." })).toBeDisabled();
    expect(page.getByRole("button", { name: "Start deduplication" }).elements()).toHaveLength(0);

    mocks.status.mockResolvedValue({ state: DeduplicationJobState.Cancelled });
    await vi.advanceTimersByTimeAsync(2_000);
    await expect.element(page.getByText("Job canceled")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Start deduplication" })).toBeVisible();
    const after = polls();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(polls()).toBe(after);
  });

  it("can cancel a run it finds after it canceled an earlier one", async () => {
    const screen = await startJob();
    await page.getByRole("button", { name: "Cancel job" }).click();
    mocks.status.mockResolvedValue({ state: DeduplicationJobState.Cancelled });
    await vi.advanceTimersByTimeAsync(2_000);
    await expect.element(page.getByText("Job canceled")).toBeVisible();

    await page.getByRole("button", { name: "Close", exact: true }).first().click();
    mockRun({ jobId: "job-b", state: DeduplicationJobState.Running });
    mocks.status.mockResolvedValue({ jobId: "job-b", state: DeduplicationJobState.Running });
    await screen.rerender({ open: true });

    const cancel = page.getByRole("button", { name: "Cancel job" });
    await expect.element(cancel).toBeEnabled();
    await cancel.click();
    expect(mocks.cancel).toHaveBeenLastCalledWith("job-b");
  });

  it("does not read the finished job's status while a second job is still being started", async () => {
    mocks.status.mockResolvedValueOnce({
      state: DeduplicationJobState.Failed,
      result: { success: false },
    });
    await startJob();
    await vi.advanceTimersByTimeAsync(2_000);
    await expect.element(page.getByText("The deduplication job failed. Try again.")).toBeVisible();
    mocks.status.mockClear();
    let accept: (job: { jobId: string }) => void = () => {};
    mocks.start.mockReturnValue(new Promise((resolve) => (accept = resolve)));

    await page.getByRole("button", { name: "Start deduplication" }).click();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(mocks.status).not.toHaveBeenCalled();

    mocks.status.mockResolvedValue({ state: DeduplicationJobState.Running });
    accept({ jobId: "job-2" });
    await vi.advanceTimersByTimeAsync(2_000);

    expect(mocks.status).toHaveBeenCalledExactlyOnceWith("job-2");
  });
});

describe("DeduplicationDialog opening on the tenant's current run", () => {
  beforeEach(() => {
    mocks.start.mockReset();
    mocks.status.mockReset();
    mocks.status.mockResolvedValue({ state: DeduplicationJobState.Running });
    mocks.current.mockReset();
    mocks.cancel.mockReset();
  });

  it.each([DeduplicationJobState.Pending, DeduplicationJobState.Running])(
    "shows the progress of a %s run and offers no Start",
    async (state) => {
      mockRun({
        jobId: "job-9",
        state,
        progress: {
          currentPhase: "Boluses",
          percentComplete: 42,
          processedRecords: 21,
          totalRecords: 50,
          groupsFound: 3,
        },
      });

      await render(DeduplicationDialog, { props: { open: true } });

      await expect.element(page.getByText("Running deduplication...")).toBeVisible();
      await expect.element(page.getByText("Boluses")).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Cancel job" })).toBeVisible();
      expect(page.getByRole("button", { name: "Start deduplication" }).elements()).toHaveLength(0);
      expect(mocks.start).not.toHaveBeenCalled();
    }
  );

  it("cancels the run it found by its id", async () => {
    mockRun({
      jobId: "job-9",
      state: DeduplicationJobState.Running,
    });
    mocks.cancel.mockResolvedValue({ cancelled: true });
    await render(DeduplicationDialog, { props: { open: true } });

    await page.getByRole("button", { name: "Cancel job" }).click();

    expect(mocks.cancel).toHaveBeenCalledWith("job-9");
  });

  it("follows the run it found until it ends", async () => {
    mockRun({
      jobId: "job-9",
      state: DeduplicationJobState.Running,
    });
    mocks.status.mockResolvedValue({
      jobId: "job-9",
      state: DeduplicationJobState.Completed,
      result: {},
    });
    await render(DeduplicationDialog, { props: { open: true } });

    await expect.poll(() => mocks.status.mock.calls, { timeout: 5_000 }).toContainEqual(["job-9"]);
    await expect.element(page.getByText("Deduplication complete").first()).toBeVisible();
  });

  it("offers Start when the tenant has had no run", async () => {
    mockRun(null);

    await render(DeduplicationDialog, { props: { open: true } });

    await expect.element(page.getByRole("button", { name: "Start deduplication" })).toBeVisible();
    expect(mocks.current).toHaveBeenCalled();
    expect(page.getByText("Running deduplication...").elements()).toHaveLength(0);
  });

  it.each([
    DeduplicationJobState.Completed,
    DeduplicationJobState.Failed,
    DeduplicationJobState.Cancelled,
  ])("offers Start when the latest run is %s", async (state) => {
    mockRun({ jobId: "job-9", state });

    await render(DeduplicationDialog, { props: { open: true } });

    await expect.poll(() => mocks.current.mock.calls.length).toBeGreaterThan(0);
    await expect.element(page.getByRole("button", { name: "Start deduplication" })).toBeVisible();
    expect(page.getByText("Running deduplication...").elements()).toHaveLength(0);
  });

  it("offers neither Start nor the intro until the first read of the current run settles", async () => {
    mocks.current.mockReturnValue(new Promise(() => {}));

    await render(DeduplicationDialog, { props: { open: true } });

    await expect.poll(() => mocks.current.mock.calls.length).toBe(1);
    expect(page.getByRole("button", { name: "Start deduplication" }).elements()).toHaveLength(0);
    expect(page.getByText(/scans all your glucose records/).elements()).toHaveLength(0);
  });

  it("makes no second read of the current run when the dialog that started a run is opened again", async () => {
    mockRun(null);
    mocks.start.mockResolvedValue({ jobId: "job-1" });
    const screen = await render(DeduplicationDialog, { props: { open: true } });
    await page.getByRole("button", { name: "Start deduplication" }).click();
    await expect.element(page.getByText("Running deduplication...")).toBeVisible();
    expect(mocks.current).toHaveBeenCalledTimes(1);

    await page.getByRole("button", { name: "Close", exact: true }).first().click();
    await screen.rerender({ open: true });

    await expect.element(page.getByText("Running deduplication...")).toBeVisible();
    expect(mocks.current).toHaveBeenCalledTimes(1);
  });

  it("keeps the run the dialog started when a slower read of the current run answers afterwards", async () => {
    let answerFirst: (answer: unknown) => void = () => {};
    mocks.current.mockReturnValueOnce(new Promise((resolve) => (answerFirst = resolve)));
    mockRun(null);
    mocks.start.mockResolvedValue({ jobId: "job-new" });
    const screen = await render(DeduplicationDialog, { props: { open: true } });
    await expect.poll(() => mocks.current.mock.calls.length).toBe(1);
    await page.getByRole("button", { name: "Close", exact: true }).first().click();
    await screen.rerender({ open: true });
    await page.getByRole("button", { name: "Start deduplication" }).click();
    await expect.element(page.getByText("Running deduplication...")).toBeVisible();

    answerFirst({
      run: { jobId: "job-old", state: DeduplicationJobState.Running },
    });
    await expect.poll(() => mocks.status.mock.calls.length, { timeout: 5_000 }).toBeGreaterThan(0);

    expect(mocks.status.mock.calls.every(([id]) => id === "job-new")).toBe(true);
  });

  it("reads the current run when the dialog opens, not before", async () => {
    mockRun({
      jobId: "job-9",
      state: DeduplicationJobState.Running,
    });
    const screen = await render(DeduplicationDialog, { props: { open: false } });
    expect(mocks.current).not.toHaveBeenCalled();

    await screen.rerender({ open: true });

    await expect.element(page.getByText("Running deduplication...")).toBeVisible();
  });

  it("does not promise a notification", async () => {
    mockRun({
      jobId: "job-9",
      state: DeduplicationJobState.Running,
    });

    await render(DeduplicationDialog, { props: { open: true } });

    await expect.element(page.getByText(/continues in the background/)).toBeVisible();
    await expect
      .element(page.getByText(words("open this dialog again to see its progress", "i")))
      .toBeVisible();
    expect(page.getByText(/notification/i).elements()).toHaveLength(0);
  });
});
