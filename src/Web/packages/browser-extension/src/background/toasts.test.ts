import { beforeAll, describe, expect, it, vi } from "vitest";
import {
  InAppNotificationType,
  NotificationActionId,
  NotificationDestination,
  NotificationLabel,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import { DEFAULT_SETTINGS } from "../lib/settings";
import type { NotificationFeatures } from "../lib/target";
import { toastFor } from "./toasts";

const ICON = "chrome-extension://id/icons/icon-128.png";
const CHROME: NotificationFeatures = { buttons: true, stayOnScreen: true };
const FIREFOX: NotificationFeatures = { buttons: false, stayOnScreen: false };

beforeAll(() => {
  vi.stubGlobal("chrome", { notifications: { TemplateType: { BASIC: "basic" } } });
});

function notification(overrides: Partial<InAppNotificationDto>): InAppNotificationDto {
  return {
    id: "n1",
    type: InAppNotificationType.AlertFiring,
    urgency: NotificationUrgency.Urgent,
    title: "Low glucose",
    subtitle: "3.4 mmol/L and falling",
    createdAt: "2026-12-10T10:00:00Z",
    actions: [{ actionId: NotificationActionId.Ack, label: NotificationLabel.Acknowledge }],
    shownInBell: true,
    raisedOnDevice: true,
    ...overrides,
  };
}

describe("toastFor", () => {
  it("raises an alert that stays on screen, with the actions the server serves as buttons", () => {
    const toast = toastFor(notification({}), DEFAULT_SETTINGS, ICON, CHROME);

    expect(toast?.options).toMatchObject({
      type: "basic",
      iconUrl: ICON,
      title: "Low glucose",
      message: "3.4 mmol/L and falling",
      priority: 2,
      requireInteraction: true,
      buttons: [{ title: "Acknowledge" }],
    });
    expect(toast?.actions).toEqual([NotificationActionId.Ack]);
  });

  it("raises nothing for a kind the person turned off", () => {
    expect(
      toastFor(notification({}), { ...DEFAULT_SETTINGS, alertNotifications: false }, ICON, CHROME)
    ).toBeNull();
    const other = notification({
      type: InAppNotificationType.SystemUpdateAvailable,
      urgency: NotificationUrgency.Info,
      raisedOnDevice: false,
    });
    expect(
      toastFor(other, { ...DEFAULT_SETTINGS, otherNotifications: false }, ICON, CHROME)
    ).toBeNull();
    expect(
      toastFor(other, { ...DEFAULT_SETTINGS, alertNotifications: false }, ICON, CHROME)
    ).not.toBeNull();
    expect(toastFor({ ...other, shownInBell: false }, DEFAULT_SETTINGS, ICON, CHROME)).toBeNull();
  });

  it("treats a notification as an alert when the server says a device raises it", () => {
    const notRaised = notification({ raisedOnDevice: false });
    expect(
      toastFor(notRaised, { ...DEFAULT_SETTINGS, alertNotifications: false }, ICON, CHROME)
    ).not.toBeNull();
    expect(
      toastFor(notRaised, { ...DEFAULT_SETTINGS, otherNotifications: false }, ICON, CHROME)
    ).toBeNull();
  });

  it("writes the text of a label key, as the app shows it", () => {
    const toast = toastFor(
      notification({
        type: InAppNotificationType.SharingLinkRotated,
        urgency: NotificationUrgency.Warn,
        raisedOnDevice: false,
        title: NotificationLabel.ShareLinkRotated,
        subtitle: undefined,
        actions: [{ actionId: NotificationActionId.Dismiss, label: NotificationLabel.Dismiss }],
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.options.title).toBe("Your sharing link was replaced");
    expect(toast?.options.message).toBe("");
    expect(toast?.options.requireInteraction).toBe(false);
    expect(toast?.options.buttons).toEqual([{ title: "Dismiss" }]);
  });

  it("keeps the first two actions, as Chrome shows two buttons at most", () => {
    const toast = toastFor(
      notification({
        actions: [
          { actionId: "a", label: "A" },
          { actionId: "b", label: "B" },
          { actionId: "c", label: "C" },
        ],
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.actions).toEqual(["a", "b"]);
  });

  it("shows a notice from outside Nocturne as its sender wrote it, under the sender's name", () => {
    const toast = toastFor(
      notification({
        type: InAppNotificationType.ExternalApp,
        urgency: NotificationUrgency.Info,
        raisedOnDevice: false,
        title: NotificationLabel.Review,
        subtitle: "Body text",
        metadata: { senderName: "Clinic" },
        actions: [],
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.options.title).toBe(NotificationLabel.Review);
    expect(toast?.options.contextMessage).toBe("From Clinic");
    expect(toast?.actions).toEqual([]);
    expect(toast?.options).not.toHaveProperty("buttons");
  });

  it("labels each button as the server serves it, so an ack that only mutes says so", () => {
    const toast = toastFor(
      notification({
        actions: [
          { actionId: NotificationActionId.Ack, label: NotificationLabel.MuteForMe },
          { actionId: NotificationActionId.Dismiss, label: NotificationLabel.Dismiss },
        ],
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.options.buttons).toEqual([{ title: "Mute for me" }, { title: "Dismiss" }]);
    expect(toast?.actions).toEqual([NotificationActionId.Ack, NotificationActionId.Dismiss]);
  });

  it("gives an external notice its link, in the sender's own words, and its dismiss", () => {
    const toast = toastFor(
      notification({
        type: InAppNotificationType.ExternalApp,
        urgency: NotificationUrgency.Info,
        raisedOnDevice: false,
        title: "From the clinic",
        actions: [
          {
            actionId: NotificationActionId.Navigate,
            label: NotificationLabel.Review,
            destination: NotificationDestination.ExternalLink,
          },
          { actionId: NotificationActionId.Dismiss, label: NotificationLabel.Dismiss },
        ],
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.options.buttons).toEqual([{ title: "review" }, { title: "Dismiss" }]);
    expect(toast?.actions).toEqual([NotificationActionId.Navigate, NotificationActionId.Dismiss]);
  });

  it("words a title and subtitle built from values", () => {
    const toast = toastFor(
      notification({
        type: InAppNotificationType.MealMatchingSuggestedMatch,
        raisedOnDevice: false,
        title: NotificationLabel.MealMatchSuggested,
        subtitle: NotificationLabel.MealMatchSuggestedSubtitle,
        metadata: {
          foodName: "Toast",
          mealName: "Breakfast",
          foodEntryCarbs: 30,
          carbIntakeMills: Date.now(),
        },
      }),
      DEFAULT_SETTINGS,
      ICON,
      CHROME
    );

    expect(toast?.options.title).toMatch(/^Confirm you ate "Toast" at \d/);
    expect(toast?.options.message).toBe("Breakfast · 30g carbs · via MyFitnessPal");
  });

  it("leaves out the buttons and the stay-on-screen option where the browser has neither", () => {
    const toast = toastFor(notification({}), DEFAULT_SETTINGS, ICON, FIREFOX);

    expect(toast?.options.title).toBe("Low glucose");
    expect(toast?.options).not.toHaveProperty("requireInteraction");
    expect(toast?.options).not.toHaveProperty("buttons");
    expect(toast?.actions).toEqual([]);
  });
});
