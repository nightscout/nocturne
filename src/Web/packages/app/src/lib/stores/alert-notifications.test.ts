import { beforeEach, describe, expect, it, vi } from "vitest";
import { NotificationLabel, type InAppNotificationDto } from "@nocturne/api-client";

const created = vi.hoisted(() => ({ close: vi.fn(), create: vi.fn() }));
vi.mock("#lib/audio/alarm-sounds.js", () => ({
  createSystemNotification: created.create,
}));
vi.mock("#lib/websocket/websocket-client.svelte.js", () => ({ WebSocketClient: class {} }));

import { closeAlertNotification, raiseAlertNotification } from "./alert-notifications.svelte";

const alert = (id: string, raisedOnDevice = true) =>
  ({
    id,
    raisedOnDevice,
    title: "Urgent low",
    subtitle: "52",
  }) as InAppNotificationDto;

describe("alert notifications", () => {
  beforeEach(() => {
    created.close.mockReset();
    created.create.mockReset().mockReturnValue({ close: created.close });
  });

  it("raises a notification the server marks raised on a device once, with sound, and nothing else", () => {
    raiseAlertNotification(alert("a"));
    raiseAlertNotification(alert("a"));
    raiseAlertNotification(alert("b", false));

    expect(created.create).toHaveBeenCalledOnce();
    expect(created.create).toHaveBeenCalledWith("Urgent low", "52", "alert-a", false);
  });

  it.each([
    {
      id: "n1",
      granted: ["alerts.readwrite"],
      instruction: " Open the rule, check its settings, and save it.",
    },
    { id: "n2", granted: ["alerts.read"], instruction: "" },
    { id: "n3", granted: undefined, instruction: "" },
  ])(
    "raises the notice that a rule cannot run, worded for a reader with $granted",
    ({ id, granted, instruction }) => {
      raiseAlertNotification(
        {
          id,
          raisedOnDevice: true,
          title: "Urgent low",
          subtitle: NotificationLabel.AlertUnevaluableSubtitle,
        } as InAppNotificationDto,
        granted
      );

      expect(created.create).toHaveBeenCalledWith(
        "Urgent low",
        `This rule cannot run as set, so it sends no alerts.${instruction}`,
        `alert-${id}`,
        false
      );
    }
  );

  it("closes an alert's notification when the alert is archived", () => {
    raiseAlertNotification(alert("c"));

    closeAlertNotification(alert("c"));

    expect(created.close).toHaveBeenCalledOnce();
  });
});
