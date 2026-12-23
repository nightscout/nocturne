import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import { UploaderPlatform, type UploaderApp, type DataSourceInfo } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  refresh: vi.fn(),
  createGrant: vi.fn(),
  lookup: vi.fn(),
  deviceApprove: vi.fn(),
}));

vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getActiveDataSources: () => remoteQuery(() => live.sources, { refresh: () => mocks.refresh() }),
  };
});

vi.mock("#lib/api/generated/directGrants.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return { create: remoteCommand((...args) => mocks.createGrant(...args)) };
});

vi.mock("#routes/(authenticated)/oauth/oauth.remote.js", async () => {
  const { createQueryResource } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getDeviceInfo: (args: unknown) => createQueryResource(() => mocks.lookup(args)),
  };
});

vi.mock("#lib/api/generated/oAuths.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return { deviceApprove: remoteCommand((...args) => mocks.deviceApprove(...args)) };
});

import UploaderSetupView from "./UploaderSetupView.svelte";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";
import { words } from "#lib/test-utils/words.js";

const live = reactiveFields({ sources: [] as unknown[] });

const XDRIP: UploaderApp = { id: "xdrip", name: "xDrip+", platform: UploaderPlatform.Android };
const AAPS: UploaderApp = { id: "aaps", name: "AndroidAPS", platform: UploaderPlatform.Android };

const OAUTH_SETUP = { connectUrl: "https://demo.example/connect/xdrip" };
const MANUAL_SETUP = { baseUrl: "https://demo.example" };

async function renderView(app: UploaderApp | null, setupResponse: object | null) {
  const onConnected = vi.fn();
  await render(UploaderSetupView, {
    props: { app, setupResponse, onBack: vi.fn(), onConnected },
  });
  return onConnected;
}

async function enterCode(code: string) {
  await page.getByPlaceholder("XXXX-YYYY").fill(code);
  await page.getByRole("button", { name: "Continue" }).click();
}

describe("UploaderSetupView", () => {
  beforeEach(() => {
    live.sources = [];
    mocks.refresh.mockReset();
    mocks.refresh.mockResolvedValue(undefined);
    mocks.createGrant.mockReset();
    mocks.lookup.mockReset();
    mocks.lookup.mockResolvedValue({
      userCode: "ABCD-EFGH",
      clientId: "xdrip-client",
      clientDisplayName: "xDrip+",
      scopes: ["entries.read"],
    });
    mocks.deviceApprove.mockReset();
    mocks.deviceApprove.mockResolvedValue({});
  });

  describe("device authorization", () => {
    it("asks the user to scan the QR code and enter the code it shows", async () => {
      await renderView(XDRIP, OAUTH_SETUP);

      await expect.element(page.getByText("Scan to connect")).toBeVisible();
      await expect.element(page.getByText("Enter authorization code")).toBeVisible();
      await expect
        .element(page.getByText(words("xDrip+ will show an 8-character code")))
        .toBeVisible();
    });

    it("offers the dashboard once the approved device sends data", async () => {
      live.sources = [{ sourceType: "xdrip", entriesLast24h: 12 } satisfies DataSourceInfo];
      const onConnected = await renderView(XDRIP, OAUTH_SETUP);

      await enterCode("ABCD-EFGH");
      await page.getByRole("button", { name: "Approve" }).click();

      await expect.element(page.getByText("Device authorized successfully.")).toBeVisible();
      await expect.element(page.getByText("You can return to your device.")).toBeVisible();
      await expect.element(page.getByText("Enter authorization code")).not.toBeInTheDocument();
      await expect.element(page.getByText(words("12 entries in the last 24 hours"))).toBeVisible();
      await page.getByRole("button", { name: "Continue to dashboard" }).click();
      expect(onConnected).toHaveBeenCalledTimes(1);
      expect(mocks.deviceApprove).toHaveBeenCalledWith({
        user_code: "ABCD-EFGH",
        approved: true,
      });
    });
  });

  it("tells the user to scan from Rockit itself", async () => {
    await renderView(
      { id: "rockit", name: "Rockit", platform: UploaderPlatform.Mobile },
      { connectUrl: "https://demo.example/connect/rockit" }
    );

    await expect.element(page.getByText(words("Select Scan a QR code instead"))).toBeVisible();
    await expect.element(page.getByText(words("with your phone's camera"))).not.toBeInTheDocument();
  });

  // The key request is held pending, so the view stays on its generating state.
  describe("manual setup", () => {
    beforeEach(() => {
      mocks.createGrant.mockReturnValue(new Promise(() => {}));
    });

    it("shows the connection details while the API key is generated", async () => {
      await renderView(AAPS, MANUAL_SETUP);

      await expect.element(page.getByText("Connection details")).toBeVisible();
      await expect
        .element(page.getByText("Enter these values in AndroidAPS's Nightscout settings."))
        .toBeVisible();
      await expect.element(page.getByText("https://demo.example")).toBeVisible();
      await expect.element(page.getByText("Generating API key...")).toBeVisible();
      expect(mocks.createGrant).toHaveBeenCalledWith(
        expect.objectContaining({ label: "AndroidAPS", scopes: ["health.readwrite"] })
      );
    });

    it("offers the dashboard once the app sends data", async () => {
      live.sources = [{ sourceType: "aaps", entriesLast24h: 5 } satisfies DataSourceInfo];
      const onConnected = await renderView(AAPS, MANUAL_SETUP);

      await expect.element(page.getByText("Receiving data")).toBeVisible();
      await page.getByRole("button", { name: "Continue to dashboard" }).click();
      expect(onConnected).toHaveBeenCalledTimes(1);
    });
  });

  it("says the setup details could not load when there is no setup response", async () => {
    await renderView(AAPS, null);

    await expect.element(page.getByText("Failed to load setup instructions")).toBeVisible();
    await expect
      .element(page.getByText("Could not load setup details for AndroidAPS. Try again."))
      .toBeVisible();
  });
});

const pollTimers = (spy: { mock: { calls: unknown[][] } }) =>
  spy.mock.calls.filter((call) => call[1] === 15_000);

describe("UploaderSetupView manual setup key and polling", () => {
  let setIntervalSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    live.sources = [];
    mocks.createGrant.mockReset();
    setIntervalSpy = vi.spyOn(globalThis, "setInterval");
  });

  afterEach(() => {
    setIntervalSpy.mockRestore();
  });

  it("generates one key and starts polling once", async () => {
    mocks.createGrant.mockResolvedValue({ token: "noc_created" });
    await renderView(AAPS, MANUAL_SETUP);

    await expect.element(page.getByText("noc_created")).toBeVisible();

    expect(mocks.createGrant).toHaveBeenCalledTimes(1);
    expect(pollTimers(setIntervalSpy)).toHaveLength(1);
  });

  it("does not start polling when unmounted while the key is pending", async () => {
    let resolveKey: (value: { token: string }) => void = () => {};
    mocks.createGrant.mockReturnValue(
      new Promise((resolve) => {
        resolveKey = resolve;
      })
    );
    const screen = await render(UploaderSetupView, {
      props: { app: AAPS, setupResponse: MANUAL_SETUP, onBack: vi.fn(), onConnected: vi.fn() },
    });
    await expect.element(page.getByText("Generating API key...")).toBeVisible();

    await screen.unmount();
    resolveKey({ token: "noc_late" });
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(pollTimers(setIntervalSpy)).toHaveLength(0);
  });

  it("shows the error and does not retry when the key request fails", async () => {
    mocks.createGrant.mockRejectedValue({
      status: 400,
      body: { message: "Label already used." },
    });
    await renderView(AAPS, MANUAL_SETUP);

    await expect.element(page.getByText("Label already used.")).toBeVisible();
    await new Promise((resolve) => setTimeout(resolve, 100));

    expect(mocks.createGrant).toHaveBeenCalledTimes(1);
    expect(pollTimers(setIntervalSpy)).toHaveLength(0);
  });
});

describe("UploaderSetupView refreshing the data sources", () => {
  const refreshes = () => mocks.refresh.mock.calls.length;

  beforeEach(() => {
    live.sources = [];
    mocks.refresh.mockReset();
    mocks.refresh.mockResolvedValue(undefined);
    mocks.createGrant.mockReset();
    mocks.createGrant.mockResolvedValue({ token: "noc_created" });
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabHidden(false);
  });

  async function renderWithKey() {
    const screen = await render(UploaderSetupView, {
      props: { app: AAPS, setupResponse: MANUAL_SETUP, onBack: vi.fn(), onConnected: vi.fn() },
    });
    await expect.element(page.getByText("noc_created")).toBeVisible();
    return screen;
  }

  it("reads them every fifteen seconds once the key exists, while the tab is visible", async () => {
    await renderWithKey();
    expect(refreshes()).toBe(0);

    await vi.advanceTimersByTimeAsync(14_000);
    expect(refreshes()).toBe(0);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(refreshes()).toBe(1);
    await vi.advanceTimersByTimeAsync(15_000);
    expect(refreshes()).toBe(2);
  });

  it("keeps its fifteen second rhythm when the data sources change without the app's data in them", async () => {
    await renderWithKey();
    await vi.advanceTimersByTimeAsync(10_000);

    live.sources = [{ sourceType: "other", entriesLast24h: 1 } satisfies DataSourceInfo];
    await vi.advanceTimersByTimeAsync(5_000);

    expect(refreshes()).toBe(1);
  });

  it("reads none before there is a key or an approved code", async () => {
    mocks.createGrant.mockReturnValue(new Promise(() => {}));
    await render(UploaderSetupView, {
      props: { app: AAPS, setupResponse: MANUAL_SETUP, onBack: vi.fn(), onConnected: vi.fn() },
    });
    await expect.element(page.getByText("Generating API key...")).toBeVisible();

    await vi.advanceTimersByTimeAsync(60_000);

    expect(refreshes()).toBe(0);
  });

  it("stops reading them while the tab is hidden, and reads them as soon as it is shown", async () => {
    await renderWithKey();

    changeTabVisibility(true);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(refreshes()).toBe(0);

    changeTabVisibility(false);
    expect(refreshes()).toBe(1);
  });

  it("stops reading them once it is gone", async () => {
    const screen = await renderWithKey();

    await screen.unmount();
    await vi.advanceTimersByTimeAsync(60_000);
    changeTabVisibility(true);
    changeTabVisibility(false);

    expect(refreshes()).toBe(0);
  });

  it("stops reading them once the app sends data", async () => {
    await renderWithKey();
    await vi.advanceTimersByTimeAsync(15_000);
    expect(refreshes()).toBe(1);

    live.sources = [{ sourceType: "aaps", entriesLast24h: 5 } satisfies DataSourceInfo];
    await expect.element(page.getByText("Receiving data")).toBeVisible();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(refreshes()).toBe(1);
  });

  it("starts reading them when the code the app shows is approved", async () => {
    await render(UploaderSetupView, {
      props: { app: XDRIP, setupResponse: OAUTH_SETUP, onBack: vi.fn(), onConnected: vi.fn() },
    });
    mocks.lookup.mockResolvedValue({
      userCode: "ABCD-EFGH",
      clientId: "xdrip-client",
      clientDisplayName: "xDrip+",
      scopes: ["entries.read"],
    });
    mocks.deviceApprove.mockResolvedValue({});
    await vi.advanceTimersByTimeAsync(60_000);
    expect(refreshes()).toBe(0);

    await enterCode("ABCD-EFGH");
    await page.getByRole("button", { name: "Approve" }).click();
    await vi.advanceTimersByTimeAsync(15_000);

    expect(refreshes()).toBe(1);
  });
});
