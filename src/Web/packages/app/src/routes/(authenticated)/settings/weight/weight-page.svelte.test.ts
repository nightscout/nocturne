import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { describe, it, expect, beforeEach, vi } from "vitest";
import type { BodyWeight } from "#lib/api/index.js";
import { remoteCommand, remoteQuery, updatedBy } from "#lib/test-stubs/remote-resource.js";

const stored: BodyWeight[] = [{ _id: "bw-1", weightKg: 72.5, mills: 1_700_000_000_000 }];

let entries = stored;

const server = vi.hoisted(() => ({
  deleteAnswer: (): Promise<unknown> => Promise.resolve(),
}));

vi.mock("#lib/api/generated/bodyWeights.generated.remote.js", () => ({
  getBodyWeights: () => remoteQuery(() => entries),
  create: remoteCommand(() => Promise.resolve()),
  deleteBodyWeight: remoteCommand(() => server.deleteAnswer()),
}));

import * as bw from "#lib/api/generated/bodyWeights.generated.remote.js";
import WeightPage from "./+page.svelte";

describe("weight settings page", () => {
  beforeEach(() => {
    entries = stored;
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    updatedBy(bw.create).length = 0;
    updatedBy(bw.deleteBodyWeight).length = 0;
    server.deleteAnswer = () => Promise.resolve();
  });

  it("refreshes the weight history the page reads when an entry is added", async () => {
    await render(WeightPage, {});

    await page.getByRole("spinbutton").fill("80");
    await page.getByRole("button", { name: "Add entry" }).click();

    await vi.waitFor(() => expect(updatedBy(bw.create)).toEqual([[bw.getBodyWeights]]));
  });

  it("shows the weights to a reader who cannot change them, with no action", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    await render(WeightPage, {});

    await expect.element(page.getByText("72.5 kg")).toBeVisible();
    await expect.element(page.getByText("You can see this page but not change it.")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByRole("spinbutton").elements()).toHaveLength(0);
    expect(page.getByText(/When you edit your current weight/).elements()).toHaveLength(0);
  });

  it("does not tell a writer that the page is read-only", async () => {
    await render(WeightPage, {});

    await expect.element(page.getByRole("button", { name: "Delete entry" })).toBeVisible();
    expect(page.getByTestId("cannot-change-note").elements()).toHaveLength(0);
  });

  it("does not say that there are no entries when the 24-hour limit can hide them", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"], limitTo24Hours: true };
    entries = [];
    await render(WeightPage, {});

    await expect.element(page.getByText("No entries in the last 24 hours")).toBeVisible();
  });

  it("takes a deleted entry off the list before the server answers", async () => {
    server.deleteAnswer = () => new Promise(() => {});
    await render(WeightPage, {});

    await expect.element(page.getByText("72.5 kg")).toBeVisible();
    await page.getByRole("button", { name: "Delete entry" }).click();
    await page.getByRole("button", { name: "Delete", exact: true }).click();

    await expect.element(page.getByText("No entries yet")).toBeVisible();
    expect(page.getByText("72.5 kg").elements()).toHaveLength(0);
  });

  it("puts a deleted entry back when the server refuses", async () => {
    let refuse!: (err: unknown) => void;
    server.deleteAnswer = () => new Promise((_, reject) => (refuse = reject));
    await render(WeightPage, {});

    await page.getByRole("button", { name: "Delete entry" }).click();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    await expect.element(page.getByText("No entries yet")).toBeVisible();

    refuse(Object.assign(new Error("boom"), { status: 500 }));

    await expect.element(page.getByText("72.5 kg")).toBeVisible();
    await expect.element(page.getByText("Failed to delete entry")).toBeVisible();
  });
});
