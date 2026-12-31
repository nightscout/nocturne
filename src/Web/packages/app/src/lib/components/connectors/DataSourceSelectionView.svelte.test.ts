import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { UploaderApp } from "@nocturne/api-client";
import { UploaderCategory, UploaderPlatform } from "@nocturne/api-client";
import DataSourceSelectionView from "./DataSourceSelectionView.svelte";

const xdrip: UploaderApp = {
  id: "xdrip",
  name: "xDrip+",
  platform: UploaderPlatform.Android,
  category: UploaderCategory.Cgm,
};

const props = {
  uploaderApps: [],
  dataSources: [],
  isLoading: false,
  loadError: null,
  onSelectConnector: vi.fn(),
  onSelectUploader: vi.fn(),
  onSkip: vi.fn(),
};

describe("DataSourceSelectionView", () => {
  it.each([
    ["with the data sources", {}],
    ["while it loads", { isLoading: true }],
    ["after a failed load", { loadError: "unavailable" }],
  ])("leaves the page title and intro to the page %s", async (_, state) => {
    const { container } = await render(DataSourceSelectionView, {
      ...props,
      connectors: [{ id: "dexcom", name: "Dexcom", available: true }],
      uploaderApps: [xdrip],
      ...state,
    });

    expect(container.childElementCount).toBeGreaterThan(0);
    expect(page.getByRole("heading", { level: 1 }).elements()).toHaveLength(0);
    expect(page.getByText(/Choose a cloud service/).elements()).toHaveLength(0);
  });

  it("does not offer Google Health, which is set up on its own page", async () => {
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [
        { id: "googlehealth", name: "Google Health", available: true },
        { id: "dexcom", name: "Dexcom", available: true },
      ],
    });

    await expect.element(page.getByText("Dexcom")).toBeInTheDocument();
    await expect.element(page.getByText("Google Health")).not.toBeInTheDocument();
  });

  it("offers an interactive session the phone apps and their platform filter", async () => {
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [{ id: "dexcom", name: "Dexcom", available: true }],
      uploaderApps: [xdrip],
    });

    await expect.element(page.getByRole("button", { name: "xDrip+" })).toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Android", exact: true }))
      .toBeInTheDocument();
    expect(page.getByText("Sign in again to connect an app.").elements()).toHaveLength(0);
  });

  it("lists an app for Android and iOS under either platform", async () => {
    const rockit: UploaderApp = {
      id: "rockit",
      name: "Rockit",
      platform: UploaderPlatform.Mobile,
      category: UploaderCategory.AidSystem,
    };
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [],
      uploaderApps: [xdrip, rockit],
    });
    const rockitButton = page.getByRole("button", { name: "Rockit" });

    await page.getByRole("button", { name: "iOS", exact: true }).click();
    await expect.element(rockitButton).toBeInTheDocument();
    expect(page.getByRole("button", { name: "xDrip+" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Android", exact: true }).click();
    await expect.element(rockitButton).toBeInTheDocument();
    await expect.element(page.getByText("Android and iOS")).toBeInTheDocument();
  });

  it("offers a handed-off session a sign-in in place of the phone apps, and keeps the cloud services", async () => {
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [{ id: "dexcom", name: "Dexcom", available: true }],
      uploaderApps: [xdrip],
      signInRequiredForApps: true,
    });

    await expect.element(page.getByText("Dexcom")).toBeInTheDocument();
    await expect.element(page.getByText("Sign in again to connect an app.")).toBeVisible();
    expect(page.getByRole("button", { name: "xDrip+" }).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Android", exact: true }).elements()).toHaveLength(0);
    expect(props.onSelectUploader).not.toHaveBeenCalled();
  });

  it("puts what the person planned first, below its own heading, and selects none of it", async () => {
    const loop: UploaderApp = { ...xdrip, id: "loop", name: "Loop" };
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [
        { id: "dexcom", name: "Dexcom", available: true },
        { id: "glooko", name: "Glooko", available: true },
      ],
      uploaderApps: [xdrip, loop],
      planned: new Set(["glooko", "loop"]),
    });

    const names = page
      .getByRole("button", { name: /Dexcom|Glooko|xDrip|Loop/ })
      .elements()
      .map((button) => button.textContent ?? "");
    expect(names.map((name) => name.match(/Dexcom|Glooko|xDrip|Loop/)?.[0])).toEqual([
      "Glooko",
      "Loop",
      "Dexcom",
      "xDrip",
    ]);
    const planned = page.getByRole("region", { name: "From your plan" });
    expect(planned.getByRole("button").elements()).toHaveLength(2);
    // An app of the plan does not go away with a filter for another phone.
    await page.getByRole("button", { name: "Android", exact: true }).click();
    await expect.element(planned.getByRole("button", { name: /Loop/ })).toBeVisible();
    expect(props.onSelectConnector).not.toHaveBeenCalled();
    expect(props.onSelectUploader).not.toHaveBeenCalled();
  });

  it("says nothing of a plan to a person who has none", async () => {
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [{ id: "dexcom", name: "Dexcom", available: true }],
      uploaderApps: [xdrip],
    });
    await expect.element(page.getByRole("button", { name: /Dexcom/ })).toBeVisible();
    expect(page.getByText("From your plan").elements()).toHaveLength(0);
    expect(page.getByRole("region").elements()).toHaveLength(0);
  });

  it("does not call a planned app connected when a connector copied its readings", async () => {
    const copied = { sourceType: "xdrip", connectorId: "nightscout" };
    await render(DataSourceSelectionView, {
      ...props,
      connectors: [],
      uploaderApps: [xdrip],
      dataSources: [copied],
      planned: new Set(["xdrip"]),
    });
    await expect.element(page.getByRole("button", { name: /xDrip/ })).toBeVisible();
    expect(page.getByText("Connected", { exact: true }).elements()).toHaveLength(0);
  });
});
