import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import AlarmActiveView from "./AlarmActiveView.svelte";

const handlers = () => ({
  isFlashing: false,
  onSnooze: vi.fn(),
  onDismiss: vi.fn(),
  onEmergencyClick: vi.fn(),
});

describe("AlarmActiveView", () => {
  it("heads the alarm with the event's message under its title, and shows no threshold", async () => {
    render(AlarmActiveView, {
      event: {
        level: "urgent",
        title: "Urgent low",
        message: "BG Now: 54 mg/dL",
      },
      profile: {
        id: "p",
        name: "My low",
        threshold: 55,
        snooze: { options: [5] },
      },
      ...handlers(),
    });

    await expect
      .element(page.getByText("Urgent low", { exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByText("BG Now: 54 mg/dL", { exact: true }))
      .toBeVisible();
    await expect.element(page.getByText("My low")).not.toBeInTheDocument();
    await expect
      .element(page.getByText("Glucose alert"))
      .not.toBeInTheDocument();
    await expect.element(page.getByText(/^55/)).not.toBeInTheDocument();
  });

  it("shows the title alone when the event has no message", async () => {
    const { container } = render(AlarmActiveView, {
      event: { level: "warn", title: "Low" },
      profile: null,
      ...handlers(),
    });

    await expect.element(page.getByText("Low", { exact: true })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Dismiss alarm" }))
      .toBeVisible();
    await expect.element(page.getByText(/^Snooze/)).not.toBeInTheDocument();
    expect(container.querySelector(".text-6xl")).toBeNull();
  });
});
