import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createRawSnippet } from "svelte";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { SetupHubItem } from "#lib/api/index.js";

const state = vi.hoisted(() => ({
  items: [] as unknown[],
  profileInUse: undefined as object | undefined,
}));

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: () => remoteQuery(() => ({ profileInUse: state.profileInUse })),
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () =>
    remoteQuery(() => ({
      items: state.items,
      resolvedCount: 0,
      openCount: state.items.length,
      totalCount: state.items.length,
      revision: "r",
      showStrip: true,
    })),
  setSetupHubItemState: vi.fn(),
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => ({ relationship: "Self" })),
}));

import GuidedLayout from "../+layout@.svelte";
import ItemPage from "./+page.svelte";

const lasting: SetupHubItem = {
  key: "TherapySettingsIncomplete" as SetupHubItem["key"],
  state: "Open" as SetupHubItem["state"],
  canSetAside: false,
  gaps: [
    {
      setting: "carb_ratio" as never,
      turnsOff: ["carbs_on_board_chart", "carbs_on_board_retrospective"] as never,
    },
    {
      setting: "insulin_action_time" as never,
      turnsOff: ["insulin_on_board_chart"] as never,
    },
  ],
};

const children = createRawSnippet(() => ({ render: () => "<p>step</p>" }));

beforeEach(() => {
  state.profileInUse = { name: "Default", source: "Entered" };
  pageState.data.effectivePermissions = ["*"];
  state.items = [lasting, { key: "Sharing", state: "Open", canSetAside: true }];
});

describe("the guided page of a lasting item", () => {
  it("offers no way to set it aside or mark it done", async () => {
    pageState.data.item = "TherapySettingsIncomplete";
    await render(GuidedLayout, { children });

    await expect.element(page.getByText("step")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Not for me" })).not.toBeInTheDocument();
    await expect.element(page.getByText("Done")).not.toBeInTheDocument();
  });

  it("still offers it on an item that can be set aside", async () => {
    pageState.data.item = "Sharing";
    await render(GuidedLayout, { children });

    await expect.element(page.getByRole("button", { name: "Not for me" })).toBeVisible();
  });

  it("links each missing setting to the page where it is set, and says it goes away on its own", async () => {
    await render(ItemPage, { data: { item: "TherapySettingsIncomplete" } as never });

    const gaps = page.getByTestId("therapy-setting-gaps");
    await expect
      .element(gaps.getByRole("link", { name: "No carb ratio." }))
      .toHaveAttribute("href", expect.stringContaining("/settings/profile"));
    await expect
      .element(gaps.getByRole("link", { name: "No insulin action time." }))
      .toHaveAttribute("href", expect.stringContaining("/setup/devices"));
    await expect
      .element(gaps)
      .toMatchTextContent(
        "No carb ratio. Not known without it: Carbs on board on the chart, Carbs on board in the retrospective."
      );
    await expect
      .element(page.getByText(/goes\s+away\s+when\s+no\s+setting\s+is\s+missing/))
      .toBeVisible();
    await expect.element(page.getByText(/marked\s+done/)).not.toBeInTheDocument();
    await expect.element(page.getByRole("link", { name: /Open settings/ })).not.toBeInTheDocument();
  });

  it("names the app that manages the profile and did not send a setting, with a link to view it", async () => {
    state.profileInUse = { name: "Default", source: "Synced", sourceName: "MyLife" };
    await render(ItemPage, { data: { item: "TherapySettingsIncomplete" } as never });

    const gaps = page.getByTestId("therapy-setting-gaps");
    await expect
      .element(gaps)
      .toMatchTextContent(
        "No carb ratio. MyLife manages this profile and did not send a carb ratio. Set the value in MyLife, or copy the profile to set it in Nocturne. Not known without it:"
      );
    expect(gaps.getByRole("link", { name: "No carb ratio." }).elements()).toHaveLength(0);
    await expect
      .element(gaps.getByRole("link", { name: "No insulin action time." }))
      .toHaveAttribute("href", expect.stringContaining("/setup/devices"));
  });

  it("only links to the profile while it is not known who manages it", async () => {
    state.profileInUse = undefined;
    await render(ItemPage, { data: { item: "TherapySettingsIncomplete" } as never });

    const gaps = page.getByTestId("therapy-setting-gaps");
    await expect
      .element(gaps)
      .toMatchTextContent("No carb ratio. View the therapy profile. Not known without it:");
    await expect
      .element(gaps.getByRole("link", { name: "View the therapy profile." }))
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile$/));
  });

  it("says no setting is missing once the server no longer lists it", async () => {
    state.items = [{ key: "Sharing", state: "Open", canSetAside: true }];
    pageState.data.item = "TherapySettingsIncomplete";
    await render(GuidedLayout, { children });
    await render(ItemPage, { data: { item: "TherapySettingsIncomplete" } as never });

    await expect
      .element(page.getByTestId("no-therapy-setting-missing"))
      .toMatchTextContent("No therapy setting is missing.");
    await expect.element(page.getByTestId("therapy-setting-gaps")).not.toBeInTheDocument();
    await expect.element(page.getByText(/marked\s+done/)).not.toBeInTheDocument();
    await expect.element(page.getByRole("link", { name: /Open settings/ })).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Not for me" })).not.toBeInTheDocument();
  });
});
