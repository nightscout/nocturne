import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { page as appPage } from "#lib/test-stubs/app-state.js";

const remote = vi.hoisted(() => ({
  availability: undefined as unknown,
  marks: [] as unknown[],
  marksFail: false,
  asked: 0,
  marksAsked: 0,
  /** While set, idle callbacks wait in `waiting` until the test runs them. */
  holdIdle: false,
  waiting: [] as (() => void)[],
  updateStatus: vi.fn(),
}));

vi.mock("#lib/utils/when-idle.js", () => ({
  whenIdle: (callback: () => void) => {
    if (remote.holdIdle) remote.waiting.push(callback);
    else queueMicrotask(callback);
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
  getAll: () => {
    remote.marksAsked += 1;
    return remote.marksFail
      ? remoteQueryError(new Error("offline"))
      : remoteQuery(() => remote.marks);
  },
  updateStatus: (arg: unknown) => remote.updateStatus(arg),
}));

import WrappedEntryCard from "./WrappedEntryCard.svelte";

const card = () => page.getByTestId("wrapped-entry");

const open = (year = 2026) => ({
  available: true,
  year,
  final: false,
  opensOn: `${year}-12-01`,
  closesOn: `${year + 1}-01-31`,
});

beforeEach(() => {
  appPage.data.effectivePermissions = ["*"];
  remote.availability = open();
  remote.marks = [];
  remote.marksFail = false;
  remote.asked = 0;
  remote.marksAsked = 0;
  remote.holdIdle = false;
  remote.waiting = [];
  remote.updateStatus.mockReset().mockResolvedValue(undefined);
});

describe("WrappedEntryCard", () => {
  it("offers the year in review while it is open", async () => {
    await render(WrappedEntryCard);

    await expect.element(card()).toMatchTextContent(/Your 2026 in review is ready/);
    await expect.element(card()).toMatchTextContent(/See what went well in 2026\./);
    await expect.element(card().getByRole("link")).toHaveAttribute("href", "/wrapped");
  });

  it("asks nothing until the page is idle", async () => {
    remote.holdIdle = true;
    await render(WrappedEntryCard);

    await expect.poll(() => remote.waiting.length).toBe(1);
    expect(remote.asked).toBe(0);
    expect(remote.marksAsked).toBe(0);

    remote.waiting.splice(0).forEach((run) => run());
    await expect.element(card()).toBeVisible();
    expect(remote.asked).toBe(1);
  });

  it("still offers it when the coach marks cannot be read", async () => {
    remote.marksFail = true;
    await render(WrappedEntryCard);

    await expect.element(card()).toBeVisible();
  });

  it("stays away outside the window", async () => {
    remote.availability = { available: false, year: 2026, reason: "NotInWindow" };
    await render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
    expect(remote.marksAsked).toBe(0);
  });

  it("stays away when there is not enough data", async () => {
    remote.availability = { available: false, year: 2026, reason: "NotEnoughData" };
    await render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("stays away once dismissed for that year", async () => {
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2026", status: "dismissed" }];
    await render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("comes back for a new year after the last one was dismissed", async () => {
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2025", status: "dismissed" }];
    await render(WrappedEntryCard);

    await expect.element(card()).toMatchTextContent(/Your 2026 in review is ready/);
  });

  it("announces the final story after the year to date was dismissed", async () => {
    remote.availability = { ...open(), final: true };
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2026", status: "dismissed" }];
    await render(WrappedEntryCard);

    await card().getByRole("button", { name: "Dismiss year in review" }).click();

    await expect.element(card()).not.toBeInTheDocument();
    expect(remote.updateStatus).toHaveBeenCalledWith({
      key: "wrapped.entry.2026.final",
      request: { status: "dismissed" },
    });
  });

  it("stays away once the final story was dismissed", async () => {
    remote.availability = { ...open(), final: true };
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2026.final", status: "dismissed" }];
    await render(WrappedEntryCard);

    await expect.poll(() => remote.marksAsked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("hides at once on dismissal and keeps the dismissal for that year", async () => {
    await render(WrappedEntryCard);

    await card().getByRole("button", { name: "Dismiss year in review" }).click();

    await expect.element(card()).not.toBeInTheDocument();
    expect(remote.updateStatus).toHaveBeenCalledWith({
      key: "wrapped.entry.2026",
      request: { status: "dismissed" },
    });
  });

  it("comes back when the dismissal could not be saved", async () => {
    remote.updateStatus.mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    await render(WrappedEntryCard);

    await card().getByRole("button", { name: "Dismiss year in review" }).click();

    await expect.element(card()).toBeVisible();
  });

  it("does not ask for a review the viewer cannot read", async () => {
    appPage.data.effectivePermissions = ["glucose.read"];
    await render(WrappedEntryCard);

    await expect.element(card()).not.toBeInTheDocument();
    expect(remote.asked).toBe(0);
    expect(remote.marksAsked).toBe(0);
  });
});
