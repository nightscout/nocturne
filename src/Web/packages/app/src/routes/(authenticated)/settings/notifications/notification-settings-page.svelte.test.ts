import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { toast } from "svelte-sonner";
import { page as pageState } from "$app/state";
import {
  AlwaysInBellReason,
  ExternalSenderKind,
  InAppNotificationType,
  NotificationCategory,
  NotificationUrgency,
  type ExternalNoticeSenderSetting,
  type NotificationBellSetting,
} from "@nocturne/api-client";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

const mocks = vi.hoisted(() => ({
  settings: [] as NotificationBellSetting[],
  setBellSetting: vi.fn(),
  senders: [] as ExternalNoticeSenderSetting[],
  setExternalSender: vi.fn(),
  askedForSenders: 0,
  sendersError: null as Error | null,
}));

vi.mock("#lib/api/generated/notifications.generated.remote.js", () => ({
  getBellSettings: () => remoteQuery(() => mocks.settings),
  setBellSetting: (arg: unknown) => remoteCommand(mocks.setBellSetting)(arg),
  getExternalSenders: () => {
    mocks.askedForSenders += 1;
    return remoteQuery(() => mocks.senders, { error: () => mocks.sendersError ?? undefined });
  },
  setExternalSender: (arg: unknown) => remoteCommand(mocks.setExternalSender)(arg),
}));

import Harness from "#lib/stores/RealtimePageHarness.test.svelte";
import NotificationSettingsPage from "./+page.svelte";

const mealMatches: NotificationBellSetting = {
  type: InAppNotificationType.MealMatchingSuggestedMatch,
  category: NotificationCategory.ActionRequired,
  shownInBell: true,
};
const ruleHeld: NotificationBellSetting = {
  type: InAppNotificationType.AlertHeld,
  category: NotificationCategory.Alert,
  alwaysInBell: AlwaysInBellReason.Safety,
  shownInBell: true,
};
const alerts: NotificationBellSetting = {
  type: InAppNotificationType.AlertFiring,
  category: NotificationCategory.Alert,
  alwaysInBell: AlwaysInBellReason.AlertRuleChannel,
  shownInBell: true,
};
const approved: NotificationBellSetting = {
  type: InAppNotificationType.MembershipApproved,
  category: NotificationCategory.Informational,
  shownInBell: false,
};

let store: RealtimeStore;

async function show() {
  return render(Harness, {
    Page: NotificationSettingsPage,
    onstore: (s: RealtimeStore) => {
      store = s;
      s.inAppNotifications = [
        {
          id: "n1",
          type: InAppNotificationType.MealMatchingSuggestedMatch,
          urgency: NotificationUrgency.Warn,
          title: "Change site",
          createdAt: new Date().toISOString(),
          shownInBell: true,
          raisedOnDevice: false,
        },
      ];
    },
  });
}

function row(type: InAppNotificationType) {
  return page.getByTestId(`notification-type-${type}`);
}

describe("notification settings page", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    mocks.settings = [mealMatches, ruleHeld, alerts, approved];
    mocks.senders = [];
    mocks.askedForSenders = 0;
    mocks.sendersError = null;
    mocks.setExternalSender.mockReset();
    mocks.setExternalSender.mockResolvedValue({ success: true });
    mocks.setBellSetting.mockReset();
    mocks.setBellSetting.mockResolvedValue({ success: true });
    pageState.data = {};
  });

  const operator: ExternalNoticeSenderSetting = {
    kind: ExternalSenderKind.Operator,
    senderId: "operator",
    name: "Example Hosting",
    muted: false,
    remindsInSpiteOfAMute: false,
  };
  const app: ExternalNoticeSenderSetting = {
    kind: ExternalSenderKind.App,
    senderId: "client-1",
    name: "Example App",
    muted: true,
    remindsInSpiteOfAMute: false,
  };
  const senderRow = (sender: ExternalNoticeSenderSetting) =>
    page.getByTestId(`notice-sender-${sender.kind}-${sender.senderId}`);

  it("lists each sender with a switch that mutes it and turns it on again", async () => {
    mocks.senders = [operator, app];
    await show();

    await expect.element(senderRow(operator).getByText("Example Hosting")).toBeVisible();
    await expect.element(senderRow(operator).getByRole("switch")).toBeChecked();
    await expect.element(senderRow(app).getByRole("switch")).not.toBeChecked();

    await senderRow(operator).getByRole("switch").click();
    await senderRow(app).getByRole("switch").click();

    await expect
      .poll(() => mocks.setExternalSender.mock.calls)
      .toEqual([
        [{ kind: ExternalSenderKind.Operator, senderId: "operator", muted: true }],
        [{ kind: ExternalSenderKind.App, senderId: "client-1", muted: false }],
      ]);
  });

  it.each([
    { owner: "an owner, before a mute", muted: false, reminds: true, shown: 1 },
    { owner: "an owner who muted", muted: true, reminds: true, shown: 1 },
    { owner: "another member", muted: true, reminds: false, shown: 0 },
  ])("says beside the operator that reminders still arrive: $owner", async (who) => {
    mocks.senders = [{ ...operator, muted: who.muted, remindsInSpiteOfAMute: who.reminds }, app];
    await show();

    await expect.element(senderRow(app)).toBeVisible();
    const sentence = /reminders about your account still reach you/;
    expect(senderRow(operator).getByText(sentence).elements()).toHaveLength(who.shown);
    expect(senderRow(app).getByText(sentence).elements()).toHaveLength(0);
  });

  it("shows no section for the operator and apps when nobody can send any", async () => {
    await show();

    await expect.element(page.getByRole("heading", { name: "Information" })).toBeVisible();
    expect(
      page.getByRole("heading", { name: "Notices from the operator and apps" }).elements()
    ).toHaveLength(0);
  });

  it.each([
    { status: 403, shown: 0 },
    { status: 500, shown: 1 },
  ])("shows an error for the senders unless the server refuses them: $status", async (failure) => {
    mocks.sendersError = Object.assign(new Error("no"), { status: failure.status });
    await show();

    await expect.element(page.getByRole("heading", { name: "Information" })).toBeVisible();
    await expect
      .poll(() => page.getByText("Could not load the senders of notices").elements())
      .toHaveLength(failure.shown);
  });

  it.each([{ refusedAsDemoSubject: true }, { isHandedOffSession: true }])(
    "does not ask for the senders, which the server refuses, for %o",
    async (data) => {
      mocks.senders = [operator];
      pageState.data = data;
      await show();

      await expect.element(page.getByRole("heading", { name: "Information" })).toBeVisible();
      expect(mocks.askedForSenders).toBe(0);
      expect(page.getByText("Could not load the senders of notices").elements()).toHaveLength(0);
    }
  );

  it("groups the types by category, with a switch for each type a member can turn off", async () => {
    await show();

    await expect.element(page.getByRole("heading", { name: "Alerts", exact: true })).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Information" })).toBeVisible();
    await expect
      .element(row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch"))
      .toBeChecked();
    await expect
      .element(row(InAppNotificationType.MembershipApproved).getByRole("switch"))
      .not.toBeChecked();
    await expect
      .element(
        row(InAppNotificationType.AlertFiring).getByRole("link", {
          name: /Alert rules/,
        })
      )
      .toHaveAttribute("href", "/alerts");
  });

  it("shows a type that always shows as always on, with the reason, and no switch", async () => {
    await show();

    const held = row(InAppNotificationType.AlertHeld);
    await expect.element(held.getByText("Always on")).toBeVisible();
    await expect
      .element(held.getByText("This notice is about the safety of the person monitored."))
      .toBeVisible();
    expect(held.getByRole("switch").elements()).toHaveLength(0);

    const firing = row(InAppNotificationType.AlertFiring);
    await expect
      .element(
        firing.getByText(
          "The in-app channel of each alert rule controls if its alerts come to you."
        )
      )
      .toBeVisible();
    await expect
      .element(firing.getByRole("link", { name: /Alert rules/ }))
      .toHaveAttribute("href", "/alerts");
    expect(firing.getByRole("switch").elements()).toHaveLength(0);
  });

  it("saves a switch for the type, and the bell follows without a reload", async () => {
    await show();

    await row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch").click();

    await expect
      .poll(() => mocks.setBellSetting.mock.calls)
      .toEqual([
        [
          {
            type: InAppNotificationType.MealMatchingSuggestedMatch,
            shownInBell: false,
          },
        ],
      ]);
    await expect.poll(() => store.inAppNotifications[0]?.shownInBell).toBe(false);
  });

  it("says so, and leaves the bell as it was, when the save fails", async () => {
    const error = vi.spyOn(toast, "error");
    mocks.setBellSetting.mockRejectedValue(Object.assign(new Error("boom"), { status: 500 }));
    await show();

    await row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch").click();

    await vi.waitFor(() => expect(error).toHaveBeenCalledOnce());
    expect(store.inAppNotifications[0]?.shownInBell).toBe(true);
    await expect
      .element(row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch"))
      .toBeChecked();
  });

  it("disables the switches, and offers the sign-in, for a session opened from a sign-in link", async () => {
    pageState.data = { isHandedOffSession: true };
    const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
    await show();

    await expect.element(page.getByTestId("sign-in-gate")).toBeVisible();
    await expect
      .element(page.getByText("Sign in again to change your notification settings."))
      .toBeVisible();
    await expect
      .element(row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch"))
      .toBeDisabled();
    await expect
      .element(row(InAppNotificationType.MembershipApproved).getByRole("switch"))
      .toBeDisabled();

    await page.getByRole("button", { name: "Sign in" }).click();
    expect(prompt).toHaveBeenCalledOnce();
  });

  it("opens the sign-in prompt, and shows no error, when the server refuses the save without the person's own sign-in", async () => {
    const error = vi.spyOn(toast, "error");
    const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
    mocks.setBellSetting.mockRejectedValue({
      status: 403,
      body: { code: "sign_in_required", message: "Sign in again." },
    });
    await show();

    await row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch").click();

    await vi.waitFor(() => expect(prompt).toHaveBeenCalledOnce());
    expect(error).not.toHaveBeenCalled();
    await expect
      .element(row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch"))
      .toBeChecked();
  });

  it("disables the switches, with the reason, for the demo visitor", async () => {
    pageState.data = { refusedAsDemoSubject: true };
    await show();

    await expect
      .element(page.getByText("You cannot change these settings in the demo."))
      .toBeVisible();
    await expect
      .element(row(InAppNotificationType.MealMatchingSuggestedMatch).getByRole("switch"))
      .toBeDisabled();
  });
});
