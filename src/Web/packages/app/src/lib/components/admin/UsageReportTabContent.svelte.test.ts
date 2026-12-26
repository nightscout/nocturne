import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import Wrapper from "./usage-report-tab-content-test-wrapper.svelte";

const report = '{\n  "schema": 1,\n  "activeTenants": 2\n}';

describe("the usage report of the administration page", () => {
  it("shows the exact text of the last report", async () => {
    await render(Wrapper, {
      status: {
        optedOut: false,
        lastSentAt: new Date("2026-12-26T12:00:00Z"),
        lastReport: report,
      },
    });

    const text = page.getByRole("region", { name: "Last report" });
    await expect.element(text).toBeVisible();
    expect(text.element().textContent).toBe(report);
  });

  it("says that no report was sent", async () => {
    await render(Wrapper, { status: { optedOut: false } });

    await expect.element(page.getByText("This server did not send a report yet.")).toBeVisible();
  });

  it("opts out with the switch, and back in", async () => {
    const onSetOptOut = vi.fn(async () => {});
    const { rerender } = await render(Wrapper, { status: { optedOut: false }, onSetOptOut });
    const toggle = page.getByRole("switch", { name: "Opt out of usage tracking" });

    await expect.element(toggle).not.toBeChecked();
    await toggle.click();
    expect(onSetOptOut).toHaveBeenLastCalledWith(true);

    await rerender({ status: { optedOut: true }, onSetOptOut });
    await expect.element(toggle).toBeChecked();
    await toggle.click();
    expect(onSetOptOut).toHaveBeenLastCalledWith(false);
  });

  it("says when the switch was not saved, and shows the stored value", async () => {
    await render(Wrapper, {
      status: { optedOut: false },
      onSetOptOut: () => Promise.reject(new Error("offline")),
    });

    const toggle = page.getByRole("switch", { name: "Opt out of usage tracking" });
    await toggle.click();

    await expect.element(page.getByRole("alert")).toBeVisible();
    await expect.element(toggle).not.toBeChecked();
  });
});
