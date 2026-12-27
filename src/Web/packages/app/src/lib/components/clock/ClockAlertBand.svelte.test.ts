import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { AlertRuleSeverity, ClockSnoozeRefusal, type ClockAlertDto } from "@nocturne/api-client";
import ClockAlertBand from "./ClockAlertBand.svelte";

const firing: ClockAlertDto = {
  id: "e",
  ruleName: "Kitchen low",
  severity: AlertRuleSeverity.Critical,
  startedAt: new Date().toISOString(),
  acknowledged: false,
  seenHere: false,
};

describe("ClockAlertBand", () => {
  it("offers no Seen button where the face's owner did not allow it", async () => {
    await render(ClockAlertBand, { alerts: [firing], now: Date.now() });

    await expect.element(page.getByText("Kitchen low")).toBeVisible();
    expect(page.getByRole("button", { name: "Seen" }).elements()).toHaveLength(0);
  });

  it("announces what fired and not its age, which changes each minute", async () => {
    await render(ClockAlertBand, { alerts: [firing], now: Date.now() });

    const announced = page.getByRole("alert").element();
    expect(announced.textContent).toContain(firing.ruleName);
    expect(announced.querySelector("[title]")).toBeNull();
  });

  it("counts up an alarm's age as the time it is given moves on", async () => {
    const startedAt = "2026-11-30T10:00:00Z";
    const props = { alerts: [{ ...firing, startedAt }] };
    const { rerender } = await render(ClockAlertBand, {
      ...props,
      now: Date.parse("2026-11-30T10:02:00Z"),
    });
    await expect.element(page.getByText("2m ago", { exact: true })).toBeVisible();

    await rerender({ now: Date.parse("2026-11-30T10:05:00Z") });

    await expect.element(page.getByText("5m ago", { exact: true })).toBeVisible();
  });

  it("records that it was seen here", async () => {
    const seen: string[] = [];
    await render(ClockAlertBand, {
      alerts: [firing],
      now: Date.now(),
      onSeen: async (id: string) => {
        seen.push(id);
      },
    });

    await page.getByRole("button", { name: "Seen" }).click();

    expect(seen).toEqual(["e"]);
  });

  it("marks an alert that is silent while a higher alert is active", async () => {
    await render(ClockAlertBand, {
      alerts: [{ ...firing, silencedAt: new Date().toISOString() }],
      now: Date.now(),
    });

    await expect.element(page.getByTestId("clock-alert-silent")).toBeVisible();
  });

  it("says so once this clock has seen it", async () => {
    await render(ClockAlertBand, {
      alerts: [{ ...firing, seenHere: true }],
      now: Date.now(),
      onSeen: async () => {},
    });

    await expect.element(page.getByText("Seen here")).toBeVisible();
    expect(page.getByRole("button", { name: "Seen" }).elements()).toHaveLength(0);
  });
  describe("acknowledge and snooze from the clock", () => {
    const offered: ClockAlertDto = {
      ...firing,
      severity: AlertRuleSeverity.Warning,
      canAcknowledge: true,
      snoozeMinutes: 15,
    };

    function hold(name: string) {
      const button = page.getByRole("button", { name }).element();
      button.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true, button: 0 }));
      return button;
    }

    it("offers nothing where the face does not allow it", async () => {
      await render(ClockAlertBand, {
        alerts: [{ ...firing, canAcknowledge: false, snoozeMinutes: undefined }],
        now: Date.now(),
        onAcknowledge: async () => true,
        onSnooze: async () => true,
      });

      await expect.element(page.getByText("Kitchen low")).toBeVisible();
      expect(page.getByRole("button", { name: "Hold to acknowledge" }).elements()).toHaveLength(0);
      expect(page.getByRole("button", { name: /Hold to snooze/ }).elements()).toHaveLength(0);
    });

    it("offers nothing when the page has no handler, whatever the alert says", async () => {
      await render(ClockAlertBand, { alerts: [offered], now: Date.now() });

      await expect.element(page.getByText("Kitchen low")).toBeVisible();
      expect(page.getByRole("button", { name: /Hold to/ }).elements()).toHaveLength(0);
    });

    it("hides snooze on an urgent alert and says why", async () => {
      await render(ClockAlertBand, {
        alerts: [
          {
            ...firing,
            canAcknowledge: true,
            snoozeMinutes: undefined,
            snoozeRefused: ClockSnoozeRefusal.Urgent,
          },
        ],
        now: Date.now(),
        onAcknowledge: async () => true,
        onSnooze: async () => true,
      });

      await expect.element(page.getByRole("button", { name: "Hold to acknowledge" })).toBeVisible();
      expect(page.getByRole("button", { name: /Hold to snooze/ }).elements()).toHaveLength(0);
      await expect
        .element(page.getByTestId("clock-alert-no-snooze"))
        .toMatchTextContent("You cannot snooze an urgent alert from a clock.");
    });

    it("hides snooze on an alert snoozed the most times it allows and says why", async () => {
      await render(ClockAlertBand, {
        alerts: [
          {
            ...firing,
            severity: AlertRuleSeverity.Warning,
            canAcknowledge: true,
            snoozeMinutes: undefined,
            snoozeRefused: ClockSnoozeRefusal.LimitReached,
          },
        ],
        now: Date.now(),
        onAcknowledge: async () => true,
        onSnooze: async () => true,
      });

      await expect.element(page.getByRole("button", { name: "Hold to acknowledge" })).toBeVisible();
      expect(page.getByRole("button", { name: /Hold to snooze/ }).elements()).toHaveLength(0);
      await expect
        .element(page.getByTestId("clock-alert-no-snooze"))
        .toMatchTextContent("This alert was snoozed the most times it allows.");
    });

    it("gives no reason where the face does not snooze", async () => {
      await render(ClockAlertBand, {
        alerts: [
          { ...firing, canAcknowledge: true, snoozeRefused: ClockSnoozeRefusal.LimitReached },
        ],
        now: Date.now(),
        onAcknowledge: async () => true,
      });

      await expect.element(page.getByRole("button", { name: "Hold to acknowledge" })).toBeVisible();
      expect(page.getByTestId("clock-alert-no-snooze").elements()).toHaveLength(0);
    });

    it("snoozes for the minutes the face offers once held, and confirms it", async () => {
      const onSnooze = vi.fn(async () => true);
      await render(ClockAlertBand, {
        alerts: [offered],
        now: Date.now(),
        onSnooze,
        holdMs: 100,
      });

      hold("Hold to snooze for 15 minutes");

      await vi.waitFor(() => expect(onSnooze).toHaveBeenCalledWith("e", 15));
      await expect
        .element(page.getByRole("status"))
        .toMatchTextContent("Snoozed for all people for 15 minutes.");
    });

    it("confirms a snooze under the alarm that was snoozed and no other", async () => {
      await render(ClockAlertBand, {
        alerts: [offered, { ...offered, id: "other", ruleName: "Bedroom high" }],
        now: Date.now(),
        onSnooze: async () => true,
        holdMs: 100,
      });

      page
        .getByRole("button", { name: "Hold to snooze for 15 minutes" })
        .last()
        .element()
        .dispatchEvent(new PointerEvent("pointerdown", { bubbles: true, button: 0 }));

      const confirmations = page.getByText("Snoozed for all people for 15 minutes.");
      await expect.element(confirmations.first()).toBeVisible();
      expect(confirmations.elements()).toHaveLength(1);
      const alarm = confirmations.element().parentElement;
      expect(alarm).toMatchTextContent("Bedroom high");
      expect(alarm).not.toMatchTextContent("Kitchen low");
    });

    it("acknowledges once held, and says so when it did not work", async () => {
      const onAcknowledge = vi.fn(async () => false);
      await render(ClockAlertBand, {
        alerts: [offered],
        now: Date.now(),
        onAcknowledge,
        holdMs: 100,
      });

      hold("Hold to acknowledge");

      await vi.waitFor(() => expect(onAcknowledge).toHaveBeenCalledWith("e"));
      await expect
        .element(page.getByRole("status"))
        .toMatchTextContent("The clock did not do this. Try again.");
    });
  });
});
