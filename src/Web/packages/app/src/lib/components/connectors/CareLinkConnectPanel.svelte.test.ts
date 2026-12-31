import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";

const mocks = vi.hoisted(() => ({
  start: vi.fn(),
  complete: vi.fn(),
  confirm: vi.fn(),
  desktopToken: vi.fn(),
}));

vi.mock("#lib/api/generated/careLinkConnects.generated.remote.js", () => ({
  start: (...args: unknown[]) => mocks.start(...args),
  complete: (...args: unknown[]) => mocks.complete(...args),
  confirm: (...args: unknown[]) => mocks.confirm(...args),
  desktopToken: (...args: unknown[]) => mocks.desktopToken(...args),
}));

import CareLinkConnectPanel from "./CareLinkConnectPanel.svelte";

describe("CareLinkConnectPanel", () => {
  beforeEach(() => {
    mocks.start.mockReset();
    mocks.complete.mockReset();
    mocks.confirm.mockReset();
    mocks.desktopToken.mockReset();
    mocks.start.mockResolvedValue({
      authorizeUrl: "https://carelink.example/authorize",
      state: "flow-state",
    });
    vi.spyOn(window, "open").mockReturnValue(null);
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("says what an empty battery or reservoir shows", async () => {
    await render(CareLinkConnectPanel);

    await expect
      .element(page.getByTestId("carelink-empty-level"))
      .toMatchTextContent(/battery or the reservoir is empty, Nocturne does not show 0/);
  });

  it("starts sign-in for the region the user picked", async () => {
    await render(CareLinkConnectPanel);

    await page.getByRole("button", { name: "US", exact: true }).click();
    await page.getByRole("button", { name: "EU / outside-US" }).click();
    await page.getByRole("button", { name: "Connect CareLink" }).click();

    await expect.poll(() => mocks.start.mock.calls.length).toBe(1);
    expect(mocks.start).toHaveBeenCalledWith({ server: "EU" });
    await expect
      .element(page.getByLabelText("Paste the copied link (or just the code)"))
      .toBeVisible();
  });

  it("stays on the region step when the server returns no sign-in URL", async () => {
    mocks.start.mockResolvedValue({ authorizeUrl: null, state: null });
    await render(CareLinkConnectPanel);

    await page.getByRole("button", { name: "Connect CareLink" }).click();

    await expect
      .element(page.getByText("Could not start CareLink sign-in. Try again."))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Connect CareLink" })).toBeVisible();
    expect(window.open).not.toHaveBeenCalled();
  });

  it("keeps the pasted code when the server cannot complete the sign-in", async () => {
    mocks.complete.mockResolvedValue({ success: false });
    const onConnected = vi.fn();
    await render(CareLinkConnectPanel, { props: { onConnected } });

    await page.getByRole("button", { name: "Connect CareLink" }).click();
    await page
      .getByLabelText("Paste the copied link (or just the code)")
      .fill("com.medtronic.carepartner:/sso?code=abc123&state=flow-state");
    await page.getByRole("button", { name: "Finish connecting" }).click();

    await expect
      .element(page.getByText("Sign-in could not be completed. Try again."))
      .toBeVisible();
    expect(mocks.complete).toHaveBeenCalledWith({ code: "abc123", state: "flow-state" });
    expect(onConnected).not.toHaveBeenCalled();
    await expect.element(page.getByRole("button", { name: "Finish connecting" })).toBeVisible();
  });

  it("names the oldest desktop app that can finish the sign-in", async () => {
    await render(CareLinkConnectPanel);

    await expect
      .element(page.getByText("You need version 0.2.0 or later of the desktop app."))
      .toBeVisible();
  });

  it("reports the return from the desktop app only after a link code", async () => {
    mocks.desktopToken.mockResolvedValue({
      linkCode: "nocturne-connect://link",
      expiresInSeconds: 600,
    });
    const onReturn = vi.fn();
    await render(CareLinkConnectPanel, { props: { onReturn } });

    window.dispatchEvent(new Event("focus"));
    expect(onReturn).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Generate link code" }).click();
    await expect.element(page.getByText("nocturne-connect://link")).toBeVisible();
    window.dispatchEvent(new Event("focus"));
    expect(onReturn).toHaveBeenCalled();
  });

  describe("the confirmation", () => {
    const yes = () => page.getByRole("button", { name: "Yes, use this account" });
    const no = () => page.getByRole("button", { name: "No", exact: true });
    const regionStep = () => page.getByRole("button", { name: "Connect CareLink" });

    async function signIn(username: string | null) {
      mocks.complete.mockResolvedValue({ success: false, confirmationRequired: true, username });
      const onConnected = vi.fn();
      await render(CareLinkConnectPanel, { props: { onConnected } });
      await page.getByRole("button", { name: "US", exact: true }).click();
      await regionStep().click();
      await page.getByLabelText("Paste the copied link (or just the code)").fill("abc123");
      await page.getByRole("button", { name: "Finish connecting" }).click();
      return onConnected;
    }

    it("asks about the account, and reports it only after Yes", async () => {
      mocks.confirm.mockResolvedValue({ connected: true, username: "sam", country: "US" });
      const onConnected = await signIn("sam");

      await expect.element(page.getByText("You signed in as sam. Use it?")).toBeVisible();
      expect(document.activeElement?.textContent).toContain("You signed in as sam. Use it?");
      expect(page.getByText("CareLink connected.").elements()).toHaveLength(0);
      expect(onConnected).not.toHaveBeenCalled();

      await yes().click();

      await expect.element(page.getByText("CareLink connected.")).toBeVisible();
      expect(mocks.confirm).toHaveBeenCalledWith({
        state: "flow-state",
        useAccount: true,
        username: undefined,
      });
      expect(onConnected).toHaveBeenCalledWith({ server: "US", username: "sam", country: "US" });
    });

    it("drops the sign-in after No, also when the answer does not reach the server", async () => {
      mocks.confirm.mockRejectedValue({ status: 503, body: { message: "Unavailable" } });
      const onConnected = await signIn("sam");

      await no().click();

      await expect.element(regionStep()).toBeVisible();
      expect(mocks.confirm).toHaveBeenCalledWith({ state: "flow-state", useAccount: false });
      expect(onConnected).not.toHaveBeenCalled();
    });

    it("says that the account is in use when No follows a Yes whose answer was lost", async () => {
      mocks.confirm.mockRejectedValueOnce({ status: 500, body: { message: "Internal Error" } });
      mocks.confirm.mockResolvedValueOnce({ connected: true, username: "sam", country: "US" });
      const onConnected = await signIn("sam");

      await yes().click();
      await expect.element(page.getByText("Could not store the CareLink account.")).toBeVisible();
      await no().click();

      await expect.element(page.getByText("CareLink connected.")).toBeVisible();
      expect(page.getByRole("alert").elements()).toHaveLength(0);
      expect(onConnected).toHaveBeenCalledWith({ server: "US", username: "sam", country: "US" });
    });

    it("needs the name typed when CareLink did not give it", async () => {
      mocks.confirm.mockResolvedValue({ connected: true, username: "alex" });
      const onConnected = await signIn(null);

      await expect.element(yes()).toBeDisabled();
      await page.getByLabelText("CareLink account name").fill("  ");
      await expect.element(yes()).toBeDisabled();
      await page.getByLabelText("CareLink account name").fill(" alex ");
      await yes().click();

      await expect.element(page.getByText("CareLink connected.")).toBeVisible();
      expect(mocks.confirm).toHaveBeenCalledWith({
        state: "flow-state",
        useAccount: true,
        username: "alex",
      });
      expect(onConnected).toHaveBeenCalledOnce();
    });

    it("starts again when the sign-in expired", async () => {
      mocks.confirm.mockRejectedValue({ status: 400, body: { message: "expired" } });
      const onConnected = await signIn("sam");

      await yes().click();

      await expect
        .element(page.getByText("The sign-in expired. Connect CareLink again."))
        .toBeVisible();
      await expect.element(regionStep()).toBeVisible();
      expect(onConnected).not.toHaveBeenCalled();
    });

    it("keeps the question when the server could not store the account", async () => {
      mocks.confirm.mockRejectedValueOnce({ status: 500, body: { message: "Internal Error" } });
      mocks.confirm.mockResolvedValueOnce({ connected: true, username: "sam" });
      await signIn("sam");

      await yes().click();
      await expect.element(page.getByText("Could not store the CareLink account.")).toBeVisible();
      await yes().click();

      await expect.element(page.getByText("CareLink connected.")).toBeVisible();
    });
  });
});
