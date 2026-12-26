import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import StepSidebarHarness from "./StepSidebarHarness.test.svelte";

const centreY = (el: Element) => {
  const r = el.getBoundingClientRect();
  return r.top + r.height / 2;
};
const centreX = (el: Element) => {
  const r = el.getBoundingClientRect();
  return r.left + r.width / 2;
};

describe("StepSidebar", () => {
  it("centres each step's label on its marker, done, current and upcoming alike", async () => {
    await render(StepSidebarHarness, { currentStep: 1 });
    await expect.element(page.getByTestId("step-who")).toBeVisible();

    for (const id of ["who", "path", "units", "connect"]) {
      const step = page.getByTestId(`step-${id}`).element();
      const marker = step.querySelector("[data-step-marker]")!;
      const label = step.querySelector("[data-step-label]")!;
      expect(Math.abs(centreY(marker) - centreY(label)), id).toBeLessThanOrEqual(1);
    }
  });

  it("runs the connector through the markers' centres", async () => {
    await render(StepSidebarHarness, { currentStep: 1 });
    await expect.element(page.getByTestId("step-who")).toBeVisible();

    const markers = [...document.querySelectorAll("[data-step-marker]")];
    const connectors = [...document.querySelectorAll("[data-step-connector] > span")];
    expect(connectors).toHaveLength(markers.length - 1);
    connectors.forEach((connector, i) => {
      expect(Math.abs(centreX(connector) - centreX(markers[i]!))).toBeLessThanOrEqual(0.5);
      const r = connector.getBoundingClientRect();
      expect(r.top).toBeGreaterThanOrEqual(markers[i]!.getBoundingClientRect().bottom);
      expect(r.bottom).toBeLessThanOrEqual(markers[i + 1]!.getBoundingClientRect().top);
    });
  });

  it("jumps to any step reached and to none after it", async () => {
    const onJumpToStep = vi.fn();
    await render(StepSidebarHarness, { currentStep: 0, furthestStep: 2, onJumpToStep });

    await page.getByRole("button", { name: "Units and timezone" }).click();

    expect(onJumpToStep).toHaveBeenCalledWith(2);
    await expect
      .element(page.getByRole("button", { name: "Connect a data source" }))
      .toBeDisabled();
  });

  it("is one control per step, which names the step and marks the current one", async () => {
    await render(StepSidebarHarness, { currentStep: 1 });

    const current = page.getByRole("button", { name: "Choose your path", exact: true });
    await expect.element(current).toHaveAttribute("aria-current", "step");
    await expect
      .element(page.getByRole("button", { name: "Who it is for", exact: true }))
      .not.toHaveAttribute("aria-current");
    expect(page.getByRole("button").elements()).toHaveLength(4);
  });
});
