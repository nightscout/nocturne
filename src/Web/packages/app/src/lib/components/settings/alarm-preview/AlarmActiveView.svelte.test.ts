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

  describe("screen flash", () => {
    const flashing = (screenFlash: boolean, isFlashing = true) =>
      render(AlarmActiveView, {
        event: { level: "urgent", title: "Urgent low" },
        profile: {
          id: "p",
          name: "My low",
          visual: { screenFlash, flashColor: "rgb(255, 0, 0)" },
          snooze: { options: [5] },
        },
        ...handlers(),
        isFlashing,
      });

    it("is a layer inside the open dialog, in the profile's colour, under its content", async () => {
      const { container } = flashing(true);

      const dialog = container.querySelector("dialog") as HTMLDialogElement;
      const flash = dialog.querySelector(
        "[data-testid=alarm-flash]"
      ) as HTMLElement;
      expect(dialog.open).toBe(true);
      expect(flash).not.toBeNull();
      expect(getComputedStyle(dialog).position).toBe("fixed");
      expect(getComputedStyle(flash).backgroundColor).toBe("rgb(255, 0, 0)");
      expect(getComputedStyle(flash).opacity).toBe("1");
      expect(getComputedStyle(flash).position).toBe("absolute");
      expect(getComputedStyle(flash).pointerEvents).toBe("none");
      const content = [...dialog.children].filter((child) => child !== flash);
      expect(content.length).toBeGreaterThan(0);
      for (const child of content) {
        expect(
          flash.compareDocumentPosition(child) &
            Node.DOCUMENT_POSITION_FOLLOWING
        ).toBeTruthy();
        expect(getComputedStyle(child).position).toBe("relative");
      }
    });

    it("is not drawn between flashes or for a profile without screen flash", async () => {
      const off = flashing(true, false);
      expect(
        off.container.querySelector("[data-testid=alarm-flash]")
      ).toBeNull();
      off.unmount();

      const never = flashing(false);
      expect(
        never.container.querySelector("[data-testid=alarm-flash]")
      ).toBeNull();
    });
  });
});
