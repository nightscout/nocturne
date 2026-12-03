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
  updateStatus: vi.fn(),
}));

vi.mock("#lib/api/generated/wrappeds.generated.remote.js", () => ({
  getAvailability: () => {
    remote.asked += 1;
    return remoteQuery(() => remote.availability);
  },
}));

vi.mock("#lib/api/generated/coachMarks.generated.remote.js", () => ({
  getAll: () => (remote.marksFail ? remoteQueryError(new Error("offline")) : remoteQuery(() => remote.marks)),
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
  remote.updateStatus.mockReset().mockResolvedValue(undefined);
});

describe("WrappedEntryCard", () => {
  it("offers the year in review while it is open", async () => {
    render(WrappedEntryCard);

    await expect.element(card()).toHaveTextContent(/Your 2026 in review is ready/);
    await expect.element(card().getByRole("link")).toHaveAttribute("href", "/wrapped");
  });

  it("still offers it when the coach marks cannot be read", async () => {
    remote.marksFail = true;
    render(WrappedEntryCard);

    await expect.element(card()).toBeVisible();
  });

  it("stays away outside the window", async () => {
    remote.availability = { available: false, year: 2026, reason: "NotInWindow" };
    render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("stays away when there is not enough data", async () => {
    remote.availability = { available: false, year: 2026, reason: "NotEnoughData" };
    render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("stays away once dismissed for that year", async () => {
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2026", status: "dismissed" }];
    render(WrappedEntryCard);

    await expect.poll(() => remote.asked).toBe(1);
    await expect.element(card()).not.toBeInTheDocument();
  });

  it("comes back for a new year after the last one was dismissed", async () => {
    remote.marks = [{ id: "m1", markKey: "wrapped.entry.2025", status: "dismissed" }];
    render(WrappedEntryCard);

    await expect.element(card()).toHaveTextContent(/Your 2026 in review is ready/);
  });

  it("hides at once on dismissal and keeps the dismissal for that year", async () => {
    render(WrappedEntryCard);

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
    render(WrappedEntryCard);

    await card().getByRole("button", { name: "Dismiss year in review" }).click();

    await expect.element(card()).toBeVisible();
  });

  it("does not ask for a review the viewer cannot read", async () => {
    appPage.data.effectivePermissions = ["glucose.read"];
    render(WrappedEntryCard);

    await expect.element(card()).not.toBeInTheDocument();
    expect(remote.asked).toBe(0);
  });
});
