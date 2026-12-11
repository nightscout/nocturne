import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const remote = vi.hoisted(() => ({
  availability: undefined as unknown,
  marks: [] as unknown[],
  marksFail: false,
  asked: 0,
  updateStatus: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("#lib/utils/when-idle.js", () => ({
  whenIdle: (callback: () => void) => {
    queueMicrotask(callback);
    return () => {};
  },
}));

vi.mock("#lib/api/generated/wrappeds.generated.remote.js", () => ({
  getAvailability: () => {
    remote.asked += 1;
    return remoteQuery(() => remote.availability);
  },
}));

vi.mock("#lib/api/generated/coachMarks.generated.remote.js", () => ({
  getAll: () =>
    remote.marksFail ? remoteQueryError(new Error("offline")) : remoteQuery(() => remote.marks),
  updateStatus: (arg: unknown) => remote.updateStatus(arg),
}));

/** The page's coach marks: absent unless a test puts one on the page. */
const coach = vi.hoisted(() => ({ context: undefined as { tipShown: boolean } | undefined }));
vi.mock("@nocturne/coach", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@nocturne/coach")>()),
  getCoachMarkContext: () => coach.context,
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: (url: string) => remote.goto(url),
}));

import WrappedAnnouncement from "./WrappedAnnouncement.svelte";

const announcement = () => page.getByRole("dialog", { name: "Your year in review is ready" });

beforeEach(() => {
  remote.availability = {
    available: true,
    year: 2026,
    final: false,
    opensOn: "2026-12-01",
    closesOn: "2027-01-31",
  };
  remote.marks = [];
  remote.marksFail = false;
  remote.asked = 0;
  remote.updateStatus.mockReset().mockResolvedValue(undefined);
  remote.goto.mockReset().mockResolvedValue(undefined);
  coach.context = undefined;
});

describe("WrappedAnnouncement", () => {
  it("says once that the year in review is open, and Not now keeps it as seen", async () => {
    const view = render(WrappedAnnouncement, { allowed: true });

    await expect.element(announcement()).toBeVisible();
    await expect.element(announcement()).toHaveAccessibleDescription("See what went well in 2026.");
    await announcement().getByRole("button", { name: "Not now" }).click();

    await expect.element(announcement()).not.toBeInTheDocument();
    expect(remote.updateStatus).toHaveBeenCalledExactlyOnceWith({
      key: "wrapped.announce.2026",
      request: { status: "dismissed" },
    });

    // The next page load reads the mark back and says nothing.
    view.unmount();
    remote.marks = [{ markKey: "wrapped.announce.2026", status: "dismissed" }];
    render(WrappedAnnouncement, { allowed: true });
    await expect.poll(() => remote.asked).toBeGreaterThan(1);
    await expect.element(announcement()).not.toBeInTheDocument();
  });

  it("waits while a coach mark tip is on screen, then stays open when the next tip shows", async () => {
    const tour = $state({ tipShown: true });
    coach.context = tour;
    render(WrappedAnnouncement, { allowed: true });

    await expect.poll(() => remote.asked).toBe(1);
    await new Promise((done) => setTimeout(done, 2000));
    await expect.element(announcement()).not.toBeInTheDocument();

    tour.tipShown = false;
    await expect.element(announcement(), { timeout: 4000 }).toBeVisible();

    tour.tipShown = true;
    await new Promise((done) => setTimeout(done, 100));
    await expect.element(announcement()).toBeVisible();
    expect(remote.updateStatus).not.toHaveBeenCalled();
  });

  it("opens the review and keeps the announcement as seen", async () => {
    render(WrappedAnnouncement, { allowed: true });

    await announcement().getByRole("button", { name: "Open" }).click();

    await expect.element(announcement()).not.toBeInTheDocument();
    expect(remote.updateStatus).toHaveBeenCalledExactlyOnceWith({
      key: "wrapped.announce.2026",
      request: { status: "completed" },
    });
    expect(remote.goto).toHaveBeenCalledWith("/wrapped");
  });

  it("counts closing it with Escape as seen", async () => {
    render(WrappedAnnouncement, { allowed: true });
    await expect.element(announcement()).toBeVisible();

    await userEvent.keyboard("{Escape}");

    await expect.element(announcement()).not.toBeInTheDocument();
    expect(remote.updateStatus).toHaveBeenCalledExactlyOnceWith({
      key: "wrapped.announce.2026",
      request: { status: "dismissed" },
    });
  });

  it("says nothing when the person opened the review from it before", async () => {
    remote.marks = [{ markKey: "wrapped.announce.2026", status: "completed" }];
    render(WrappedAnnouncement, { allowed: true });

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(announcement()).not.toBeInTheDocument();
  });

  it("says nothing when the review is not open", async () => {
    remote.availability = { available: false };
    render(WrappedAnnouncement, { allowed: true });

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(announcement()).not.toBeInTheDocument();
  });

  it("asks nothing and says nothing to a viewer who cannot read reports", async () => {
    render(WrappedAnnouncement, { allowed: false });

    await new Promise((done) => setTimeout(done, 50));
    expect(remote.asked).toBe(0);
    await expect.element(announcement()).not.toBeInTheDocument();
  });

  it("says nothing when the coach marks cannot be read, so it never shows twice", async () => {
    remote.marksFail = true;
    render(WrappedAnnouncement, { allowed: true });

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(announcement()).not.toBeInTheDocument();
  });
});
