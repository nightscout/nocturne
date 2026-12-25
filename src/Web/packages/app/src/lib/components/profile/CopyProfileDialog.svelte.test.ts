import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const profiles = vi.hoisted(() => ({ copy: vi.fn() }));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  copyProfile: profiles.copy,
}));

import CopyProfileDialog from "./CopyProfileDialog.svelte";

const oncopied = vi.fn();
const props = {
  open: true,
  profileName: "Loop@@@@@1700000000000",
  displayName: "Loop",
  profileNames: ["Loop@@@@@1700000000000"],
  oncopied,
};
const submit = () => page.getByRole("button", { name: "Copy profile" });
const name = () => page.getByRole("textbox", { name: "Name of the copy" });

beforeEach(() => {
  profiles.copy.mockReset().mockResolvedValue({});
  oncopied.mockReset();
});

describe("CopyProfileDialog", () => {
  it("asks whether the copy becomes the default, with yes preselected", async () => {
    await render(CopyProfileDialog, props);

    await expect
      .element(page.getByRole("dialog"))
      .toMatchTextContent(/Copy Loop to your own profile/);
    await expect.element(page.getByRole("dialog")).not.toMatchTextContent(/@@@@@/);
    await expect.element(page.getByRole("radio", { name: /^Yes/ })).toBeChecked();
    await expect.element(page.getByText(/can dose\s+with these values/)).toBeVisible();
    await submit().click();

    await expect
      .poll(() => profiles.copy.mock.calls)
      .toEqual([
        [{ profileName: "Loop@@@@@1700000000000", newName: "My profile", makeDefault: true }],
      ]);
    await expect.poll(() => oncopied.mock.calls).toEqual([["My profile"]]);
  });

  it("leaves the default alone when the person says no", async () => {
    await render(CopyProfileDialog, props);
    await page.getByRole("radio", { name: /^No/ }).click();
    await submit().click();

    await expect.poll(() => profiles.copy.mock.calls[0]?.[0].makeDefault).toBe(false);
  });

  it("does not ask while an uploaded profile had a recent update, and says why", async () => {
    await render(CopyProfileDialog, {
      ...props,
      blockedBy: {
        profileName: "Loop@@@@@1700000000000",
        displayName: "Loop",
        updatedRecently: true,
        lastUpdate: new Date("2026-12-10T12:00:00Z"),
      } as never,
    });

    expect(page.getByRole("radio").elements()).toHaveLength(0);
    await expect
      .element(page.getByTestId("copy-not-default"))
      .toMatchTextContent(/Loop had an update on .*2026.*last 30 days/);
    await submit().click();

    await expect.poll(() => profiles.copy.mock.calls[0]?.[0].makeDefault).toBe(false);
  });

  it("proposes a free name and refuses one in use, whatever its case", async () => {
    await render(CopyProfileDialog, { ...props, profileNames: ["Loop", "my profile"] });

    await expect.element(name()).toHaveValue("My profile 2");
    await userEvent.fill(name(), "LOOP");
    await expect.element(page.getByText("Another profile has this name.")).toBeVisible();
    await expect.element(submit()).toBeDisabled();
  });

  it("stays open and says why when the server refuses", async () => {
    profiles.copy.mockRejectedValue({ status: 409, body: { message: "Correct them first." } });
    await render(CopyProfileDialog, props);
    await submit().click();

    await expect.element(page.getByText("Correct them first.")).toBeVisible();
    expect(oncopied).not.toHaveBeenCalled();
  });
});
