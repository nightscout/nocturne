import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const profiles = vi.hoisted(() => ({ edit: vi.fn(), refresh: vi.fn() }));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  editProfile: profiles.edit,
  getProfileSummary: () => ({ refresh: profiles.refresh }),
}));

import { InsulinActionTimeSource } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import ProfileActionTimeCard from "./ProfileActionTimeCard.svelte";

const field = () => page.getByRole("spinbutton", { name: "Insulin action time (DIA)" });
const save = () => page.getByRole("button", { name: "Save" });
const set = () => page.getByRole("button", { name: "Set the insulin action time" });
const edit = () => page.getByRole("button", { name: "Edit Insulin action time (DIA)" });

beforeEach(() => {
  profiles.edit.mockReset().mockResolvedValue({});
  profiles.refresh.mockReset().mockResolvedValue(undefined);
});

describe("ProfileActionTimeCard", () => {
  it("shows the value and offers no change without a version", async () => {
    const view = await render(ProfileActionTimeCard, { profileName: "Loop", hours: 6 });
    await expect.element(page.getByText("6 hours")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);

    await view.rerender({ hours: 0 });
    await expect.element(page.getByText("Not set")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it.each([undefined, 0])(
    "starts blank for a profile with a value of %s, and sends only what was typed",
    async (hours) => {
      await render(ProfileActionTimeCard, { profileName: "Mine", hours, versionId: "v1" });
      await set().click();

      await expect.element(field()).toHaveValue(null);
      await expect.element(save()).toBeDisabled();
      await expect.element(page.getByText(/Earlier dates stay without a value/)).toBeVisible();
      await userEvent.fill(field(), "4.5");
      await save().click();

      await expect
        .poll(() => profiles.edit.mock.calls)
        .toEqual([
          [
            {
              profileName: "Mine",
              versionId: "v1",
              glucoseUnits: glucoseUnits.current,
              dia: 4.5,
            },
          ],
        ]);
      await expect.element(save()).not.toBeInTheDocument();
    }
  );

  it("changes a stored value, and says what the save does before it", async () => {
    await render(ProfileActionTimeCard, { profileName: "Mine", hours: 5, versionId: "v1" });
    expect(
      page.getByText(/An app that imports its settings from Nocturne can dose with/).elements()
    ).toHaveLength(0);
    await edit().click();

    await expect.element(field()).toHaveValue(5);
    await expect
      .element(page.getByText(/An app that imports its settings from Nocturne can dose with/))
      .toBeVisible();
    await expect.element(page.getByText(/Earlier dates keep the value they had/)).toBeVisible();
  });

  it.each([
    ["0", /greater than zero/],
    ["-3", /greater than zero/],
    ["300", /48 hours or less/],
  ])("refuses %s", async (typed, text) => {
    await render(ProfileActionTimeCard, { profileName: "Mine", hours: 5, versionId: "v1" });
    await edit().click();
    await userEvent.fill(field(), typed);

    await expect.element(page.getByText(text)).toBeVisible();
    await expect.element(save()).toBeDisabled();
  });

  it("forgets what was typed when the person cancels", async () => {
    await render(ProfileActionTimeCard, { profileName: "Mine", hours: 5, versionId: "v1" });
    await edit().click();
    await userEvent.fill(field(), "7");
    await page.getByRole("button", { name: "Cancel" }).click();

    await edit().click();
    await expect.element(field()).toHaveValue(5);
    expect(profiles.edit).not.toHaveBeenCalled();
  });

  it("names the primary insulin whose time is used, while the value is read and while it is edited", async () => {
    await render(ProfileActionTimeCard, {
      profileName: "Mine",
      hours: 5,
      versionId: "v1",
      inUse: {
        source: InsulinActionTimeSource.PrimaryInsulin,
        hours: 3.5,
        primaryInsulinName: "Fiasp",
      },
    });
    const note = page.getByTestId("action-time");

    await expect.element(note).toMatchTextContent(/uses the action time of Fiasp, 3\.5 hours/);
    await edit().click();
    await expect.element(note).toBeVisible();
  });

  it.each([InsulinActionTimeSource.Profile, InsulinActionTimeSource.ExternalProfile])(
    "says nothing of an insulin when the time in use comes from %s",
    async (source) => {
      await render(ProfileActionTimeCard, {
        profileName: "Mine",
        hours: 5,
        inUse: { source, hours: 5 },
      });

      await expect.element(page.getByText("5 hours")).toBeVisible();
      expect(page.getByTestId("action-time").elements()).toHaveLength(0);
    }
  );

  it("sends the version it opened with, and shows a conflict with the stored values", async () => {
    profiles.edit.mockRejectedValue({
      status: 409,
      body: { message: "This profile has changed since you opened it." },
    });
    const view = await render(ProfileActionTimeCard, {
      profileName: "Mine",
      hours: 5,
      versionId: "v1",
    });
    await edit().click();
    await view.rerender({ versionId: "v2", hours: 6 });
    await save().click();

    await expect.element(page.getByText(/has changed since you opened it/)).toBeVisible();
    expect(profiles.edit.mock.calls[0][0]).toMatchObject({ versionId: "v1", dia: 5 });
    expect(profiles.refresh).toHaveBeenCalledOnce();
    await expect.element(page.getByText("6 hours")).toBeVisible();
  });

  it("keeps what was typed when the save fails", async () => {
    profiles.edit.mockRejectedValue({ status: 500 });
    await render(ProfileActionTimeCard, { profileName: "Mine", hours: 5, versionId: "v1" });
    await edit().click();
    await userEvent.fill(field(), "7");
    await save().click();

    await expect.element(page.getByRole("alert").last()).toBeVisible();
    await expect.element(field()).toHaveValue(7);
    await expect.element(save()).toBeEnabled();
  });
});
