import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";
import { ClockScreenState } from "@nocturne/api-client";

let faces: { id: string; name: string; screen?: { state: ClockScreenState } }[] = [];
const mocks = vi.hoisted(() => ({ refresh: vi.fn() }));

vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => ({
  list: () => remoteQuery(() => faces, { refresh: mocks.refresh }),
  create: vi.fn(),
  remove: vi.fn(),
  getById: (id: string) =>
    remoteQuery(() => ({
      id,
      config: { rows: [], settings: { showAlerts: true, allowAcknowledge: true } },
    })),
}));
vi.mock("#lib/api/generated/clockFaceDatas.generated.remote.js", () => ({
  getClockFaceParts: () => remoteQuery(() => []),
}));
vi.mock("#lib/components/clock/ClockFacePreview.svelte", () => ({ default: () => {} }));

import ClockPage from "./+page.svelte";

describe("clock page", () => {
  beforeEach(() => {
    page.data.effectivePermissions = ["glucose.read"];
    faces = [{ id: "face-1", name: "Bedside" }];
    mocks.refresh.mockReset();
    mocks.refresh.mockResolvedValue(undefined);
  });

  it("offers a viewer the faces and no way to create, edit or delete one", async () => {
    await render(ClockPage);

    await expect.element(browserPage.getByText("Bedside")).toBeVisible();
    await expect.element(browserPage.getByRole("button", { name: "Open" })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "New clock" }).query()).toBeNull();
    expect(browserPage.getByRole("button", { name: "Edit" }).query()).toBeNull();
    expect(browserPage.getByRole("button", { name: "Delete Bedside" }).query()).toBeNull();
  });

  it("offers a caller holding sharing.manage create, edit and delete", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(ClockPage);

    await expect.element(browserPage.getByRole("button", { name: "New clock" })).toBeVisible();
    await expect.element(browserPage.getByRole("button", { name: "Edit" })).toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: "Delete Bedside" }))
      .toBeInTheDocument();
  });

  it("opens a clock from its name with the keyboard, and names each delete button by its clock", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    faces = [
      { id: "face-1", name: "Bedside" },
      { id: "face-2", name: "Kitchen" },
    ];
    await render(ClockPage);

    await expect
      .element(browserPage.getByRole("link", { name: "Bedside" }))
      .toHaveAttribute("href", "/clock/face-1");
    await browserPage.getByRole("button", { name: "Delete Kitchen" }).click();
    await expect
      .element(
        browserPage.getByText(
          'Delete "Kitchen"? In about one minute, each screen that shows this clock stops showing it.',
          { exact: false }
        )
      )
      .toBeVisible();
  });

  it("offers to set up a screen only to a caller holding sharing.manage", async () => {
    const viewer = await render(ClockPage);
    await expect.element(browserPage.getByText("Bedside")).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Set up a screen" }).query()).toBeNull();
    viewer.unmount();

    page.data.effectivePermissions = ["sharing.manage"];
    await render(ClockPage);
    await expect
      .element(browserPage.getByRole("button", { name: "Set up a screen" }))
      .toBeVisible();
  });

  it("opens the setup sheet with the face's link and what its saved settings let the screen do", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(ClockPage);

    await browserPage.getByRole("button", { name: "Set up a screen" }).click();

    const sheet = browserPage.getByRole("dialog", { name: "Set up a screen" });
    await expect.element(sheet).toBeVisible();
    await expect
      .element(sheet.getByRole("textbox", { name: "Clock link" }))
      .toHaveValue(`${page.url.origin}/clock/face-1`);
    await expect.element(sheet.getByText(/The screen shows the clock "Bedside"/)).toBeVisible();
    await expect.element(sheet.getByText(/hold a button to acknowledge the alert/)).toBeVisible();
  });

  it("offers the create button on an empty list only to a caller holding sharing.manage", async () => {
    faces = [];
    const viewer = await render(ClockPage);
    await expect.element(browserPage.getByText("No clocks yet")).toBeVisible();
    expect(browserPage.getByRole("button", { name: "New clock" }).query()).toBeNull();
    viewer.unmount();

    page.data.effectivePermissions = ["sharing.manage"];
    await render(ClockPage);
    // One in the page's header and one in the empty state.
    await expect
      .poll(() => browserPage.getByRole("button", { name: "New clock" }).all())
      .toHaveLength(2);
  });

  it("shows whether a screen is showing each face", async () => {
    faces = [
      { id: "face-1", name: "Bedside", screen: { state: ClockScreenState.Asleep } },
      { id: "face-2", name: "Kitchen", screen: { state: ClockScreenState.Never } },
    ];
    await render(ClockPage);

    await expect.element(browserPage.getByText("Screen asleep")).toBeVisible();
    await expect.element(browserPage.getByText("Not opened yet")).toBeVisible();
  });

  describe("refreshing the faces", () => {
    beforeEach(() => {
      vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });

    afterEach(() => {
      vi.useRealTimers();
      setTabHidden(false);
    });

    it("reads them again every minute while the tab is visible", async () => {
      await render(ClockPage);
      await expect.element(browserPage.getByText("Bedside")).toBeVisible();

      await vi.advanceTimersByTimeAsync(59_000);
      expect(mocks.refresh).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(mocks.refresh).toHaveBeenCalledOnce();
      await vi.advanceTimersByTimeAsync(60_000);
      expect(mocks.refresh).toHaveBeenCalledTimes(2);
    });

    it("stops reading them while the tab is hidden, and reads them as soon as it is shown", async () => {
      await render(ClockPage);
      await expect.element(browserPage.getByText("Bedside")).toBeVisible();

      changeTabVisibility(true);
      await vi.advanceTimersByTimeAsync(180_000);
      expect(mocks.refresh).not.toHaveBeenCalled();

      changeTabVisibility(false);
      expect(mocks.refresh).toHaveBeenCalledOnce();
    });

    it("stops reading them once the page is gone", async () => {
      const screen = await render(ClockPage);
      await expect.element(browserPage.getByText("Bedside")).toBeVisible();

      await screen.unmount();
      await vi.advanceTimersByTimeAsync(180_000);

      expect(mocks.refresh).not.toHaveBeenCalled();
    });
  });
});
