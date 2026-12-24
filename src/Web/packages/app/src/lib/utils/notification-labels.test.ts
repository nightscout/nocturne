import { describe, expect, it } from "vitest";
import { NotificationLabel } from "@nocturne/api-client";
import { resolveNotificationLabel } from "./notification-labels.svelte";

describe("resolveNotificationLabel", () => {
  it("words every label the backend files", () => {
    for (const label of Object.values(NotificationLabel)) {
      expect(resolveNotificationLabel(label), label).not.toBe(label);
    }
  });

  it("words the dismiss action of an external notice", () => {
    expect(resolveNotificationLabel(NotificationLabel.Dismiss)).toBe("Dismiss");
  });

  it("words the two labels an alert's ack is served with", () => {
    expect(resolveNotificationLabel(NotificationLabel.Acknowledge)).toBe("Acknowledge");
    expect(resolveNotificationLabel(NotificationLabel.MuteForMe)).toBe("Mute for me");
  });

  it("words the accept and manage keys actions", () => {
    expect(resolveNotificationLabel(NotificationLabel.Accept)).toBe("Accept");
    expect(resolveNotificationLabel(NotificationLabel.ManageKeys)).toBe("Manage keys");
  });

  describe("for a notice about an alert rule", () => {
    const checkSettings = " Open the rule, check its settings, and save it.";
    const notices = [
      [NotificationLabel.AlertUnevaluableSubtitle, checkSettings],
      [NotificationLabel.AlertPartlyUnevaluableSubtitle, checkSettings],
      [NotificationLabel.AlertRepeatUnevaluableSubtitle, checkSettings],
      [NotificationLabel.AlertNoLevelZeroChannelSubtitle, " Open the rule and check its channels."],
      [
        NotificationLabel.AlertOpenExerciseSubtitle,
        " Open the rule to set the end. You must have the treatments.readwrite permission.",
      ],
      [
        NotificationLabel.AlertOpenExerciseSilentSubtitle,
        " Open the rule to set the end. You must have the treatments.readwrite permission.",
      ],
      [
        NotificationLabel.AlertOpenPumpConnectionSubtitle,
        " Open the rule to set the end. You must have the devices.readwrite permission.",
      ],
      [
        NotificationLabel.AlertOpenPumpConnectionSilentSubtitle,
        " Open the rule to set the end. You must have the devices.readwrite permission.",
      ],
      [NotificationLabel.AlertHeldSubtitle, " Open the rule to see the cause."],
    ] as const;

    it.each(notices)("tells a reader who can change it what to do: %s", (label, instruction) => {
      const wrong = resolveNotificationLabel(label);

      expect(resolveNotificationLabel(label, ["alerts.readwrite"])).toBe(wrong + instruction);
      expect(resolveNotificationLabel(label, ["*"])).toBe(wrong + instruction);
    });

    it.each(notices)("tells any other reader only what is wrong: %s", (label) => {
      expect(resolveNotificationLabel(label)).not.toContain("Open the rule");
      expect(resolveNotificationLabel(label, ["alerts.read", "therapy.readwrite"])).toBe(
        resolveNotificationLabel(label)
      );
    });

    it("sends a reader to the rule for a missing setting only when they can also set it", () => {
      const label = NotificationLabel.AlertForecastOffSubtitle;
      const wrong = resolveNotificationLabel(label);

      expect(wrong).toMatch(/a therapy setting is not set\.$/);
      expect(resolveNotificationLabel(label, ["alerts.readwrite"])).toBe(wrong);
      expect(resolveNotificationLabel(label, ["therapy.readwrite"])).toBe(wrong);
      expect(resolveNotificationLabel(label, ["alerts.readwrite", "therapy.readwrite"])).toBe(
        `${wrong} Open the rule to see which setting.`
      );
    });

    it("adds nothing to a label that is not about a rule's settings", () => {
      for (const label of [NotificationLabel.AlertHeldClosedSubtitle, NotificationLabel.Dismiss]) {
        expect(resolveNotificationLabel(label, ["*"])).toBe(resolveNotificationLabel(label));
      }
    });
  });

  it("returns text that is not a label as it is", () => {
    expect(resolveNotificationLabel("Urgent low")).toBe("Urgent low");
    expect(resolveNotificationLabel("constructor")).toBe("constructor");
  });

  it("returns nothing for nothing", () => {
    expect(resolveNotificationLabel(undefined)).toBe("");
    expect(resolveNotificationLabel(null)).toBe("");
  });
});
