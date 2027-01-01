import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InAppNotificationType, NotificationLabel } from "@nocturne/api-client";
import {
  notificationSubtitle,
  notificationTitle,
  resolveNotificationLabel,
} from "./notification-labels.svelte";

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

  describe("for a label worded with values", () => {
    const at = (day: number, hour: number) => new Date(2026, 6, day, hour, 30).getTime();
    const british = { locale: "en-GB", hour12: false };
    const text = (label: NotificationLabel, metadata?: Record<string, unknown>, format = british) =>
      resolveNotificationLabel(label, [], { metadata, format });

    beforeEach(() => {
      vi.useFakeTimers({ now: at(21, 15) });
    });
    afterEach(() => {
      vi.useRealTimers();
    });

    it("words the meal's time on the reader's own clock and in their format", () => {
      const meal = (carbIntakeMills: number, format = british) =>
        text(NotificationLabel.MealMatchSuggested, { foodName: "Toast", carbIntakeMills }, format);

      expect(meal(at(21, 0))).toBe('Confirm you ate "Toast" at 0:30');
      expect(meal(at(20, 23))).toBe('Confirm you ate "Toast" yesterday at 23:30');
      expect(meal(at(19, 7))).toBe('Confirm you ate "Toast" on 19 Jul at 7:30');
      expect(meal(at(19, 7), { locale: "en-US", hour12: true })).toMatch(
        /^Confirm you ate "Toast" on Jul 19 at 7:30\sAM$/
      );
    });

    it("words the values of every other label", () => {
      expect(
        text(NotificationLabel.MealMatchSuggestedSubtitle, {
          mealName: "Breakfast",
          foodEntryCarbs: 30.4,
        })
      ).toBe("Breakfast · 30g carbs · via MyFitnessPal");
      expect(text(NotificationLabel.MealMatchSuggestedSubtitle, { mealName: "Breakfast" })).toBe(
        "Breakfast · carbs unknown · via MyFitnessPal"
      );
      expect(text(NotificationLabel.MembershipRequested, { requesterName: "Ada" })).toBe(
        "Membership request from Ada"
      );
      expect(text(NotificationLabel.AlertResolvedAfterSubtitle, { resolvedAfterMinutes: 40 })).toBe(
        "Resolved after 40 min"
      );
      expect(text(NotificationLabel.UpdateAvailable, { Version: "1.2.3" })).toBe(
        "Nocturne 1.2.3 is available"
      );
      expect(text(NotificationLabel.ReleaseInstalled, { Version: "1.2.3" })).toBe(
        "Nocturne is now on version 1.2.3"
      );
      expect(text(NotificationLabel.TeamRenamed, { oldName: "A", newName: "B" })).toBe(
        "The team A is now named B."
      );
    });

    it("words a key found in old records for the person who can replace it", () => {
      const own = NotificationLabel.ApiKeyInRecordsSubtitle;
      const member = NotificationLabel.ApiKeyInRecordsMemberSubtitle;
      expect(text(own, { keyName: "xDrip" })).toBe(
        "The API key xDrip was in the text of old records. Nocturne removed it there. Make a new key and delete this one."
      );
      expect(text(own, {})).toBe(
        "An API key was in the text of old records. Nocturne removed it there. Make a new key and delete the old one."
      );
      expect(text(member, { keyName: "xDrip" })).toBe(
        "The API key xDrip of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete this one."
      );
      expect(text(member, {})).toBe(
        "The API key of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete the old one."
      );
    });

    it("tells the reader to check the API tokens of a key with full access only, also when the key is of a member", () => {
      const check =
        "An API token made or read with the old key still works after that, so check the API tokens in Connections too.";
      for (const [limited, fullAccess] of [
        [
          NotificationLabel.ApiKeyInRecordsSubtitle,
          NotificationLabel.ApiKeyInRecordsFullAccessSubtitle,
        ],
        [
          NotificationLabel.ApiKeyInRecordsMemberSubtitle,
          NotificationLabel.ApiKeyInRecordsMemberFullAccessSubtitle,
        ],
      ] as const) {
        for (const metadata of [{ keyName: "xDrip" }, {}]) {
          expect(text(limited, metadata)).not.toContain("API token");
          expect(text(fullAccess, metadata)).toBe(`${text(limited, metadata)} ${check}`);
        }
        expect(resolveNotificationLabel(fullAccess)).toBe(text(fullAccess, {}));
      }
    });

    it("words the total and a line for each sender of a refused key", () => {
      const refusedKeys = [
        {
          count: 1200,
          address: "203.0.113.7",
          app: "xDrip+ #2",
          key: "revoked_key",
          label: "Kitchen tablet",
        },
        { count: 1, address: "203.0.113.8", app: null, key: "unknown_key", label: null },
        { count: 2, address: null, app: "Trio", key: "expired_app_connection", label: null },
        { count: 2, address: "203.0.113.9", key: "a_kind_of_a_newer_server" },
      ];
      expect(
        text(NotificationLabel.KeyRefusedSubtitle, { refusedCount: 1205, refusedKeys })?.split("\n")
      ).toEqual([
        "Nocturne refused 1,205 requests, because the key was wrong, revoked or expired. Set a correct key in the app.",
        "Refused 1,200 times: 203.0.113.7, xDrip+ #2, revoked key Kitchen tablet",
        "Refused 1 time: 203.0.113.8, unknown key",
        "Refused 2 times: Trio, expired app connection",
      ]);
      expect(text(NotificationLabel.KeyRefusedSubtitle, { refusedCount: 3 })).toBe(
        resolveNotificationLabel(NotificationLabel.KeyRefusedSubtitle)
      );
    });

    it("says that a member is paused, and tells nobody to set another key for them", () => {
      const paused = [
        {
          count: 2,
          address: "203.0.113.7",
          app: "xDrip+",
          key: "paused_member_key",
          label: "Kitchen tablet",
        },
        { count: 1, address: "203.0.113.7", app: null, key: "paused_member_key", label: null },
        {
          count: 1,
          address: null,
          app: "Trio",
          key: "paused_member_app_connection",
          label: "Trio",
        },
        { count: 1, address: null, app: "Loop", key: "paused_member_app_connection", label: null },
      ];
      const lines = [
        "Refused 2 times: 203.0.113.7, xDrip+, key Kitchen tablet of a paused member",
        "Refused 1 time: 203.0.113.7, key of a paused member",
        "Refused 1 time: Trio, app connection Trio of a paused member",
        "Refused 1 time: Loop, app connection of a paused member",
      ];
      const words = (metadata: Record<string, unknown>) =>
        text(NotificationLabel.KeyRefusedSubtitle, metadata)?.split("\n");

      expect(
        words({
          refusedCount: 5,
          refusedKeys: paused,
          refusedPausedMember: true,
          refusedOnlyPausedMembers: true,
        })
      ).toEqual([
        "Nocturne refused 5 requests with the key of a paused member. A new key does not help.",
        ...lines,
      ]);
      expect(
        words({
          refusedCount: 6,
          refusedKeys: [...paused, { count: 1, app: "Trio", key: "unknown_key" }],
          refusedPausedMember: true,
          refusedOnlyPausedMembers: false,
        })
      ).toEqual([
        "Nocturne refused 6 requests, because the key was wrong, revoked or expired, or the member is paused. Set a correct key in the app. A new key does not help a paused member.",
        ...lines,
        "Refused 1 time: Trio, unknown key",
      ]);
    });

    it("names the connector that needs a person to sign in", () => {
      expect(
        text(NotificationLabel.ConnectorSignInNeeded, { connectorName: "MiniMed CareLink" })
      ).toBe("MiniMed CareLink needs your action to sign in");
      expect(text(NotificationLabel.ConnectorSignInNeeded, {})).toBe(
        "A connector needs your action to sign in"
      );
    });

    it("says how many doses of which connector, and what the basal rate is now", () => {
      expect(text(NotificationLabel.DosesUnread, { connectorName: "Glooko", unreadCount: 2 })).toBe(
        "Doses from Glooko that Nocturne could not read: 2"
      );
      const program = { connectorName: "mylife", basalProgramName: "Day" };
      expect(
        text(NotificationLabel.BasalProgramUnreadSubtitle, {
          ...program,
          keepsEarlierVersion: true,
        })
      ).toContain(
        "It uses the last version that it could read, and the pump possibly runs other rates."
      );
      expect(
        text(NotificationLabel.BasalProgramUnreadSubtitle, {
          ...program,
          keepsEarlierVersion: false,
        })
      ).toContain("There is no basal rate for this program.");
      expect(text(NotificationLabel.DosesUnread, {})).toBe("Nocturne could not read a dose");
    });

    it("words the label without a value that is missing or not of its kind", () => {
      expect(text(NotificationLabel.MembershipRequested, {})).toBe("You have a membership request");
      expect(
        text(NotificationLabel.MealMatchSuggested, { foodName: "Toast", carbIntakeMills: "soon" })
      ).toBe("Confirm a meal");
      expect(text(NotificationLabel.TeamRenamed, { newName: "B" })).toBe("A team has a new name");
    });
  });

  it("shows the text of a sender outside Nocturne as written, also when it looks like a label", () => {
    const notice = {
      type: InAppNotificationType.ExternalApp,
      title: NotificationLabel.MembershipRequested,
      subtitle: NotificationLabel.Dismiss,
      metadata: { requesterName: "Ada" },
      shownInBell: true,
      raisedOnDevice: false,
    };
    const format = { locale: "en-GB", hour12: false };
    expect(notificationTitle(notice, format)).toBe("membership_requested");
    expect(notificationSubtitle(notice, format)).toBe("dismiss");
    expect(
      notificationTitle({ ...notice, type: InAppNotificationType.MembershipRequested }, format)
    ).toBe("Membership request from Ada");
  });

  describe("for a field that holds a person's words", () => {
    const format = { locale: "en-GB", hour12: false };
    const notice = (type: InAppNotificationType) => ({
      type,
      title: NotificationLabel.Review,
      subtitle: NotificationLabel.Accept,
      shownInBell: true,
      raisedOnDevice: false,
    });
    const typesWhere = (asWritten: (type: InAppNotificationType) => boolean) =>
      Object.values(InAppNotificationType).filter(asWritten).sort();

    it("shows the title as written for the name of a rule and for a sender outside Nocturne", () => {
      expect(typesWhere((type) => notificationTitle(notice(type), format) === "review")).toEqual([
        "alert.firing",
        "alert.held",
        "alert.unevaluable",
        "external.app",
        "external.operator",
      ]);
    });

    it("shows the subtitle as written for a message with a request to join and for a sender outside Nocturne", () => {
      expect(typesWhere((type) => notificationSubtitle(notice(type), format) === "accept")).toEqual(
        ["external.app", "external.operator", "membership.requested"]
      );
    });

    it("names an alert with no title as a notification", () => {
      expect(
        notificationTitle({ ...notice(InAppNotificationType.AlertFiring), title: "" }, format)
      ).toBe("Notification");
    });
  });
});
