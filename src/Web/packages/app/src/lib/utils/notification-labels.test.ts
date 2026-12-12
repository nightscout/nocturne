import { describe, expect, it } from "vitest";
import { NotificationLabel } from "@nocturne/api-client";
import { resolveNotificationLabel } from "./notification-labels";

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

  it("returns text that is not a label as it is", () => {
    expect(resolveNotificationLabel("Urgent low")).toBe("Urgent low");
    expect(resolveNotificationLabel("constructor")).toBe("constructor");
  });

  it("returns nothing for nothing", () => {
    expect(resolveNotificationLabel(undefined)).toBe("");
    expect(resolveNotificationLabel(null)).toBe("");
  });
});
