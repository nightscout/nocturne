import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import MessageBanner from "./MessageBanner.svelte";

describe("MessageBanner", () => {
  it("renders nothing for no message", async () => {
    render(MessageBanner, { message: null });

    expect(page.getByRole("status").elements()).toHaveLength(0);
    expect(page.getByRole("alert").elements()).toHaveLength(0);
  });

  it("announces a success as a status", async () => {
    render(MessageBanner, { message: { kind: "success", text: "Device removed." } });

    await expect.element(page.getByRole("status")).toHaveTextContent("Device removed.");
    expect(page.getByRole("alert").elements()).toHaveLength(0);
  });

  it("passes a success's wash through", async () => {
    render(MessageBanner, {
      message: { kind: "success", text: "Device removed.", wash: false },
    });

    const banner = page.getByRole("status");
    await expect.element(banner).toHaveTextContent("Device removed.");
    expect(banner.element().querySelector("canvas")).toBeNull();
  });

  it("announces an error as an alert", async () => {
    render(MessageBanner, { message: { kind: "error", text: "Could not remove the device." } });

    await expect.element(page.getByRole("alert")).toHaveTextContent("Could not remove the device.");
    expect(page.getByRole("status").elements()).toHaveLength(0);
  });
});
