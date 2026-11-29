import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { DeduplicationJobState } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  start: vi.fn(),
  status: vi.fn(),
  cancel: vi.fn(),
}));

vi.mock("#lib/api/generated/deduplications.generated.remote.js", async () => {
  const { createQueryResource } = await import("#lib/test-stubs/remote-resource.js");
  return {
    startDeduplicationJob: () => mocks.start(),
    getJobStatus: (id: string) => createQueryResource(async () => mocks.status(id)),
    cancelJob: (id: string) => mocks.cancel(id),
  };
});

import DeduplicationDialog from "./DeduplicationDialog.svelte";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";

const polls = () => mocks.status.mock.calls.length;

async function startJob() {
  const screen = render(DeduplicationDialog, { props: { open: true } });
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
    render(DeduplicationDialog, { props: { open: true } });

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

  it.each([DeduplicationJobState.Completed, DeduplicationJobState.Failed, DeduplicationJobState.Cancelled])(
    "stops reading the status once the job is %s",
    async (state) => {
      mocks.status.mockResolvedValue({ state, result: { errorMessage: "It stopped." } });
      await startJob();

      await vi.advanceTimersByTimeAsync(2_000);
      await expect.poll(polls).toBe(1);
      await vi.advanceTimersByTimeAsync(60_000);

      expect(polls()).toBe(1);
    }
  );

  it("stops reading the status once the job is canceled from the dialog", async () => {
    await startJob();

    await page.getByRole("button", { name: "Cancel job" }).click();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(mocks.cancel).toHaveBeenCalledWith("job-1");
    expect(polls()).toBe(0);
  });

  it("does not read the finished job's status while a second job is still being started", async () => {
    mocks.status.mockResolvedValueOnce({ state: DeduplicationJobState.Failed, result: { errorMessage: "No." } });
    await startJob();
    await vi.advanceTimersByTimeAsync(2_000);
    await expect.element(page.getByText("No.")).toBeVisible();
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
