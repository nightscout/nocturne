import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";

const mocks = vi.hoisted(() => ({
  lookup: vi.fn(),
  deviceApprove: vi.fn(),
  refresh: vi.fn(),
  sources: [] as unknown[],
}));

vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getActiveDataSources: () =>
      remoteQuery(() => mocks.sources, { refresh: () => mocks.refresh() }),
  };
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

import QuickConnect from "./QuickConnect.svelte";
import { PRELUDE, XDRIP } from "./quick-connect-apps.svelte.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";

describe("QuickConnect", () => {
  beforeEach(() => {
    mocks.lookup.mockReset();
    mocks.lookup.mockResolvedValue({
      userCode: "ABCD-EF",
      clientId: "xdrip-client",
      clientDisplayName: "xDrip+",
      scopes: ["entries.read"],
    });
    mocks.deviceApprove.mockReset();
    mocks.deviceApprove.mockResolvedValue({});
    mocks.refresh.mockReset();
    mocks.refresh.mockResolvedValue(undefined);
    mocks.sources = [];
  });

  it("checks for data again as soon as the device is approved", async () => {
    await render(QuickConnect, { props: { app: XDRIP, instanceUrl: "https://demo.example/" } });
    await expect.poll(() => mocks.refresh.mock.calls.length).toBe(1);

    await page.getByPlaceholder("XXXX-YYYY").fill("ABCD-EF");
    await page.getByRole("button", { name: "Continue" }).click();
    await page.getByRole("button", { name: "Approve" }).click();

    await expect.poll(() => mocks.refresh.mock.calls.length).toBe(2);
  });

  it("shows the camera link for xDrip+, whose QR code the phone camera opens", async () => {
    await render(QuickConnect, { props: { app: XDRIP, instanceUrl: "https://demo.example/" } });

    await expect
      .element(page.getByRole("img", { name: "QR code to connect xDrip+" }))
      .toBeInTheDocument();
    await expect
      .element(page.getByText("Scan this QR code with your phone's camera"))
      .toBeVisible();
    await expect.element(page.getByText("https://demo.example/connect/xdrip")).toBeInTheDocument();
  });

  it("sends a Prelude user to the scanner in the app, and waits for no data", async () => {
    await render(QuickConnect, { props: { app: PRELUDE, instanceUrl: "https://demo.example/" } });

    await expect
      .element(page.getByRole("img", { name: "QR code to connect Prelude" }))
      .toBeInTheDocument();
    await expect
      .element(
        page.getByText("In Prelude, select Settings → Account → Connect with QR and scan this code")
      )
      .toBeVisible();
    await expect.element(page.getByText("Or open this link on your phone")).not.toBeInTheDocument();
    await expect.element(page.getByRole("status")).not.toBeInTheDocument();
    expect(mocks.refresh).not.toHaveBeenCalled();
  });

  describe("checking for the device", () => {
    const checks = () => mocks.refresh.mock.calls.length;

    beforeEach(() => {
      vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });

    afterEach(() => {
      vi.useRealTimers();
      vi.restoreAllMocks();
      setTabHidden(false);
    });

    async function renderWaiting() {
      const screen = await render(QuickConnect, {
        props: { app: XDRIP, instanceUrl: "https://demo.example/" },
      });
      await expect.poll(checks).toBe(1);
      return screen;
    }

    it("checks every ten seconds while the tab is visible", async () => {
      await renderWaiting();

      await vi.advanceTimersByTimeAsync(9_000);
      expect(checks()).toBe(1);
      await vi.advanceTimersByTimeAsync(1_000);
      expect(checks()).toBe(2);
      await vi.advanceTimersByTimeAsync(10_000);
      expect(checks()).toBe(3);
    });

    it("stops checking while the tab is hidden, and checks as soon as it is shown", async () => {
      await renderWaiting();

      changeTabVisibility(true);
      await vi.advanceTimersByTimeAsync(60_000);
      expect(checks()).toBe(1);

      changeTabVisibility(false);
      await expect.poll(checks).toBe(2);
    });

    it("stops checking once it is gone", async () => {
      const screen = await renderWaiting();

      await screen.unmount();
      await vi.advanceTimersByTimeAsync(60_000);

      expect(checks()).toBe(1);
    });

    it("stops checking once the device has connected", async () => {
      await renderWaiting();
      await vi.advanceTimersByTimeAsync(10_000);
      expect(checks()).toBe(2);

      mocks.sources = [{ sourceType: "xDrip" }];
      await vi.advanceTimersByTimeAsync(10_000);
      await expect.element(page.getByText("Connected. Data is flowing from xDrip+.")).toBeVisible();
      expect(checks()).toBe(3);

      await vi.advanceTimersByTimeAsync(60_000);
      expect(checks()).toBe(3);
    });

    it("checks again from the button once it has given up", async () => {
      await renderWaiting();
      const realNow = Date.now();
      vi.spyOn(Date, "now").mockReturnValue(realNow + 61_000);
      await vi.advanceTimersByTimeAsync(10_000);
      await expect
        .element(page.getByText("No data from xDrip+ yet.", { exact: false }))
        .toBeVisible();
      const afterTimeout = checks();

      await vi.advanceTimersByTimeAsync(60_000);
      expect(checks()).toBe(afterTimeout);

      vi.mocked(Date.now).mockReturnValue(realNow + 61_000);
      await page.getByRole("button", { name: "Check now" }).click();
      expect(checks()).toBe(afterTimeout + 1);
      await expect.element(page.getByText("Waiting for data from xDrip+...")).toBeVisible();
      await vi.advanceTimersByTimeAsync(10_000);
      expect(checks()).toBe(afterTimeout + 2);
    });
  });
});
