import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => ({ requestCode: vi.fn(), complete: vi.fn() }));

vi.mock("#lib/api/generated/glookoXtConnects.generated.remote.js", () => ({
  requestCode: (...args: unknown[]) => mocks.requestCode(...args),
  complete: (...args: unknown[]) => mocks.complete(...args),
}));

import GlookoXtConnectPanel from "./GlookoXtConnectPanel.svelte";

async function askForACode() {
  await page.getByLabelText("Password").fill("secret");
  await page.getByRole("button", { name: "Send me a code" }).click();
}

describe("GlookoXtConnectPanel", () => {
  beforeEach(() => {
    mocks.requestCode.mockReset().mockResolvedValue(undefined);
    mocks.complete.mockReset().mockResolvedValue({
      email: "patient@example.com",
      tokenExpiresAt: "2027-12-24T12:00:00Z",
    });
  });

  it("asks for a code with the password, then trades the code and says when the sign-in ends", async () => {
    const onConnected = vi.fn();
    await render(GlookoXtConnectPanel, { props: { email: "patient@example.com", onConnected } });

    await askForACode();
    expect(mocks.requestCode).toHaveBeenCalledWith({
      email: "patient@example.com",
      password: "secret",
    });

    await page.getByLabelText("Code from the email").fill(" 1234 ");
    await page.getByRole("button", { name: "Connect", exact: true }).click();

    await expect
      .element(page.getByText("Glooko XT is connected as patient@example.com."))
      .toBeVisible();
    await expect.element(page.getByText(/The sign-in ends on .*2027/)).toBeVisible();
    expect(mocks.complete).toHaveBeenCalledWith({ email: "patient@example.com", code: "1234" });
    expect(onConnected).toHaveBeenCalledWith("patient@example.com");
  });

  it("stays on the password step when Glooko XT refuses the password", async () => {
    mocks.requestCode.mockRejectedValue(new Error("refused"));
    await render(GlookoXtConnectPanel, { props: { email: "patient@example.com" } });

    await askForACode();

    await expect.element(page.getByRole("alert")).toBeVisible();
    await expect.element(page.getByLabelText("Password")).toHaveValue("secret");
  });

  it("forgets the password when the person starts again", async () => {
    await render(GlookoXtConnectPanel, { props: { email: "patient@example.com" } });
    await askForACode();

    await page.getByRole("button", { name: "Start again" }).click();

    await expect.element(page.getByLabelText("Password")).toHaveValue("");
  });
});
