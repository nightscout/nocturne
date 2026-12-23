import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => ({ lookup: vi.fn(), deviceApprove: vi.fn(), toDataURL: vi.fn() }));

// The bundled CommonJS module is read as its own default, so the mock answers either way.
vi.mock("qrcode", () => ({
  toDataURL: mocks.toDataURL,
  default: { toDataURL: mocks.toDataURL },
}));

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

import RockitQuickConnect from "./RockitQuickConnect.svelte";

describe("RockitQuickConnect", () => {
  beforeEach(() => {
    mocks.toDataURL.mockReset();
    mocks.toDataURL.mockResolvedValue("data:image/gif;base64,R0lGODlhAQABAAAAACwAAAAAAQABAAA=");
    mocks.lookup.mockReset();
    mocks.lookup.mockResolvedValue({
      userCode: "ABCD-EFGH",
      clientId: "rockit-client",
      clientDisplayName: "Rockit",
      scopes: ["glucose.readwrite"],
    });
    mocks.deviceApprove.mockReset();
    mocks.deviceApprove.mockResolvedValue({});
  });

  it("puts only the connect page's address in the QR code", async () => {
    await render(RockitQuickConnect, { props: { instanceUrl: "https://demo.example/" } });

    await expect.element(page.getByAltText("QR code to connect Rockit")).toBeVisible();
    expect(mocks.toDataURL.mock.calls[0]?.[0]).toBe("https://demo.example/connect/rockit");
  });

  it("approves the code Rockit shows", async () => {
    await render(RockitQuickConnect, { props: { instanceUrl: "https://demo.example" } });

    await page.getByPlaceholder("XXXX-YYYY").fill("ABCD-EFGH");
    await page.getByRole("button", { name: "Continue" }).click();
    await page.getByRole("button", { name: "Approve" }).click();

    await expect
      .poll(() => mocks.deviceApprove.mock.calls[0]?.[0])
      .toEqual({ user_code: "ABCD-EFGH", approved: true });
  });
});
