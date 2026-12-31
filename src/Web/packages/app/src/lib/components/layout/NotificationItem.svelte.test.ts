import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, onTestFinished } from "vitest";
import { page as pageState } from "$app/state";
import {
  InAppNotificationType,
  MissingTherapySetting,
  NotificationActionId,
  NotificationDestination,
  NotificationLabel,
  NotificationUrgency,
  type InAppNotificationDto,
  type NotificationActionDto,
} from "@nocturne/api-client";
import { formatMediumDate } from "#lib/utils/formatting.js";
import NotificationItem from "./NotificationItem.svelte";

const RULE = "0199a1b2-0000-7000-8000-0000000000aa";
const STOP = "2026-12-01T00:00:00.0000000Z";

const EDIT_ALERT: NotificationActionDto = {
  actionId: NotificationActionId.OpenRule,
  label: NotificationLabel.EditAlert,
  destination: NotificationDestination.AlertRule,
};

function notice(state: string, metadata: Record<string, unknown> = {}): InAppNotificationDto {
  const [title, subtitle] =
    state === "stopped"
      ? [NotificationLabel.AlertChannelStopped, NotificationLabel.AlertChannelStoppedSubtitle]
      : [
          NotificationLabel.AlertChannelNoRecipient,
          NotificationLabel.AlertChannelNoRecipientSubtitle,
        ];
  return {
    id: "n1",
    type: InAppNotificationType.AlertChannelNotSending,
    urgency: NotificationUrgency.Warn,
    title,
    subtitle,
    createdAt: new Date().toISOString(),
    shownInBell: true,
    raisedOnDevice: false,
    metadata: {
      alertRuleId: RULE,
      channelType: "webhook",
      state,
      alertRuleName: "Low",
      ...metadata,
    },
    actions: [EDIT_ALERT],
  } as InAppNotificationDto;
}

describe("NotificationItem alert channel notice", () => {
  it("titles, words and links a stopped channel", async () => {
    await render(NotificationItem, {
      notification: notice("stopped", { stopsAt: STOP, destinationLabel: "Family hook" }),
    });

    await expect.element(page.getByText("An alert channel stopped")).toBeVisible();
    await expect
      .element(page.getByText(`Low: Family hook stopped on ${formatMediumDate(STOP)}.`))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Edit this alert" }))
      .toHaveAttribute("href", expect.stringMatching(new RegExp(`/alerts/${RULE}$`)));
  });

  it("titles, words and links a channel with no recipient", async () => {
    await render(NotificationItem, { notification: notice("no_recipient") });

    await expect.element(page.getByText("An alert channel has no recipient")).toBeVisible();
    await expect.element(page.getByText("Low: Webhook has no recipient.")).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Edit this alert" }))
      .toHaveAttribute("href", expect.stringMatching(new RegExp(`/alerts/${RULE}$`)));
  });

  it("shortens the sentence for a field the metadata lacks", async () => {
    await render(NotificationItem, {
      notification: notice("stopped", { alertRuleName: undefined, stopsAt: undefined }),
    });

    await expect.element(page.getByText("Webhook stopped.")).toBeVisible();
    expect(page.getByText(/stopped on/).elements()).toHaveLength(0);
  });

  it("offers no link when the server serves none", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    onTestFinished(() => {
      pageState.data = {};
    });
    await render(NotificationItem, {
      notification: { ...notice("no_recipient"), actions: [] },
    });

    await expect.element(page.getByText("Low: Webhook has no recipient.")).toBeVisible();
    expect(page.getByRole("link", { name: "Edit this alert" }).elements()).toHaveLength(0);
  });
});

describe("NotificationItem rule notice", () => {
  afterEach(() => {
    pageState.data = {};
  });

  it.each([
    {
      granted: ["alerts.readwrite"],
      instruction: " Open the rule, check its settings, and save it.",
    },
    { granted: ["alerts.read"], instruction: "" },
  ])("words the notice for a reader with $granted", async ({ granted, instruction }) => {
    pageState.data = { effectivePermissions: granted };
    await render(NotificationItem, {
      notification: {
        id: "r1",
        type: InAppNotificationType.AlertUnevaluable,
        urgency: NotificationUrgency.Urgent,
        title: "Urgent low",
        subtitle: NotificationLabel.AlertUnevaluableSubtitle,
        createdAt: new Date().toISOString(),
        shownInBell: true,
        raisedOnDevice: true,
      } as InAppNotificationDto,
    });

    await expect
      .element(
        page.getByText(`This rule cannot run as set, so it sends no alerts.${instruction}`, {
          exact: true,
        })
      )
      .toBeVisible();
  });
});

describe("NotificationItem team rename notice", () => {
  function renamed(metadata: Record<string, unknown>): InAppNotificationDto {
    return {
      id: "n2",
      type: InAppNotificationType.TeamRenamed,
      urgency: NotificationUrgency.Info,
      title: NotificationLabel.TeamRenamed,
      createdAt: new Date().toISOString(),
      metadata,
    } as InAppNotificationDto;
  }

  it("words the notice from the old and the new name", async () => {
    await render(NotificationItem, {
      notification: renamed({ oldName: "Clinic", newName: "Ward 4" }),
    });

    await expect.element(page.getByText("The team Clinic is now named Ward 4.")).toBeVisible();
    expect(page.getByText(NotificationLabel.TeamRenamed).elements()).toHaveLength(0);
  });

  it("never shows the raw title when the metadata lacks a name", async () => {
    await render(NotificationItem, { notification: renamed({ newName: "Ward 4" }) });

    await expect.element(page.getByText("A team has a new name")).toBeVisible();
    expect(page.getByText(NotificationLabel.TeamRenamed).elements()).toHaveLength(0);
    expect(page.getByText(/is now named/).elements()).toHaveLength(0);
  });
});

describe("NotificationItem team staff notice", () => {
  const TEAM = "0199a1b2-0000-7000-8000-0000000000bb";

  function staffNotice(
    type: string,
    title: string,
    metadata: Record<string, unknown>
  ): InAppNotificationDto {
    return {
      id: "n3",
      type,
      urgency: NotificationUrgency.Info,
      title,
      createdAt: new Date().toISOString(),
      metadata,
      actions: metadata.teamId
        ? [
            {
              actionId: NotificationActionId.OpenTeam,
              label: NotificationLabel.OpenTeam,
              destination: NotificationDestination.Team,
            },
          ]
        : [],
    } as InAppNotificationDto;
  }

  const waiting = (metadata: Record<string, unknown>) =>
    staffNotice(
      InAppNotificationType.TeamStaffWaiting,
      NotificationLabel.TeamStaffWaiting,
      metadata
    );

  it("says that one staff member waits", async () => {
    await render(NotificationItem, {
      notification: waiting({ team: "Ward 4", teamId: TEAM, count: 1 }),
    });

    await expect.element(page.getByText("Team staff are waiting for your approval")).toBeVisible();
    await expect
      .element(
        page.getByText(
          "Team Ward 4: 1 staff member is waiting for your approval. They cannot see this site's data until an owner approves them."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Open the team" }))
      .toHaveAttribute(
        "href",
        expect.stringMatching(new RegExp(`/settings/members\\?team=${TEAM}$`))
      );
  });

  it("says how many staff members wait", async () => {
    await render(NotificationItem, {
      notification: waiting({ team: "Ward 4", teamId: TEAM, count: 11 }),
    });

    await expect
      .element(
        page.getByText(
          "Team Ward 4: 11 staff members are waiting for your approval. They cannot see this site's data until an owner approves them."
        )
      )
      .toBeVisible();
  });

  it("says that the team has new staff who can see the site", async () => {
    await render(NotificationItem, {
      notification: staffNotice(
        InAppNotificationType.TeamStaffJoined,
        NotificationLabel.TeamStaffJoined,
        { team: "Ward 4", teamId: TEAM }
      ),
    });

    await expect.element(page.getByText("A team has new staff")).toBeVisible();
    await expect
      .element(page.getByText("The team Ward 4 has new staff who can now see this site's data."))
      .toBeVisible();
    await expect.element(page.getByRole("link", { name: "Open the team" })).toBeVisible();
  });

  it("shows the title alone, never the raw key, when the metadata names no team", async () => {
    await render(NotificationItem, { notification: waiting({ count: 3 }) });

    await expect.element(page.getByText("Team staff are waiting for your approval")).toBeVisible();
    expect(page.getByText(NotificationLabel.TeamStaffWaiting).elements()).toHaveLength(0);
    expect(page.getByText(/waiting for your approval\./).elements()).toHaveLength(0);
    expect(page.getByRole("link", { name: "Open the team" }).elements()).toHaveLength(0);
  });
});

describe("NotificationItem external notice", () => {
  function external(
    type: InAppNotificationType.ExternalOperator | InAppNotificationType.ExternalApp,
    metadata: Record<string, unknown>
  ): InAppNotificationDto {
    return {
      id: "n4",
      type,
      urgency: NotificationUrgency.Info,
      title: NotificationLabel.UpdateAvailable,
      subtitle: "Your plan renews on 1 December.\n<b>Not bold</b>",
      createdAt: new Date().toISOString(),
      metadata,
      actions: [
        ...(metadata.linkUrl
          ? [
              {
                actionId: NotificationActionId.Navigate,
                label: metadata.linkLabel,
                variant: "default",
                destination: NotificationDestination.ExternalLink,
              },
            ]
          : []),
        { actionId: NotificationActionId.Dismiss, label: NotificationLabel.Dismiss },
      ],
    } as InAppNotificationDto;
  }

  it("shows the operator's text as written, under the operator's name", async () => {
    await render(NotificationItem, {
      notification: external(InAppNotificationType.ExternalOperator, {
        senderKind: "operator",
        senderName: "Nocturne.run",
      }),
    });

    await expect.element(page.getByText(NotificationLabel.UpdateAvailable)).toBeVisible();
    await expect.element(page.getByText("From Nocturne.run", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/<b>Not bold<\/b>/)).toBeVisible();
    expect(page.getByText(/connected app/).elements()).toHaveLength(0);
  });

  it("marks an app's notice as from a connected app", async () => {
    await render(NotificationItem, {
      notification: external(InAppNotificationType.ExternalApp, {
        senderKind: "app",
        senderName: "Sugarmate",
      }),
    });

    await expect.element(page.getByText("From Sugarmate · connected app")).toBeVisible();
  });

  it("opens the link in a new tab, under the sender's own words", async () => {
    const actions: string[] = [];
    await render(NotificationItem, {
      notification: external(InAppNotificationType.ExternalApp, {
        senderName: "Sugarmate",
        linkUrl: "https://app.sugarmate.io/plan",
        linkLabel: NotificationLabel.Review,
      }),
      onAction: (action: NotificationActionDto) => actions.push(action.actionId!),
    });

    const link = page.getByRole("link", { name: "review", exact: true });
    await expect.element(link).toHaveAttribute("href", "https://app.sugarmate.io/plan");
    await expect.element(link).toHaveAttribute("target", "_blank");
    await expect.element(link).toHaveAttribute("rel", "noopener noreferrer");

    await page.getByRole("button", { name: "Dismiss" }).click();
    expect(actions).toEqual(["dismiss"]);
  });

  it("offers no link that is not https", async () => {
    await render(NotificationItem, {
      notification: external(InAppNotificationType.ExternalOperator, {
        senderName: "Nocturne.run",
        linkUrl: "javascript:alert(1)",
        linkLabel: "Open",
      }),
    });

    await expect.element(page.getByRole("button", { name: "Dismiss" })).toBeVisible();
    expect(page.getByRole("link", { name: "Open" }).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Open" }).elements()).toHaveLength(0);
  });

  it("offers no Dismiss the server does not serve", async () => {
    await render(NotificationItem, {
      notification: {
        ...external(InAppNotificationType.ExternalApp, { senderName: "Sugarmate" }),
        actions: [],
      },
    });

    await expect.element(page.getByText("From Sugarmate · connected app")).toBeVisible();
    expect(page.getByRole("button", { name: "Dismiss" }).elements()).toHaveLength(0);
  });
});

describe("NotificationItem served actions", () => {
  function alert(label: string): InAppNotificationDto {
    return {
      id: "alert-1",
      type: InAppNotificationType.AlertFiring,
      urgency: NotificationUrgency.Urgent,
      title: "Low",
      createdAt: new Date().toISOString(),
      shownInBell: true,
      raisedOnDevice: true,
      actions: [{ actionId: NotificationActionId.Ack, label }],
    } as InAppNotificationDto;
  }

  it("labels an ack Mute for me when the server serves it so, whatever the page's permissions", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    const actions: string[] = [];

    await render(NotificationItem, {
      notification: alert(NotificationLabel.MuteForMe),
      onAction: (action: NotificationActionDto) => actions.push(action.actionId!),
    });

    await page.getByRole("button", { name: "Mute for me" }).click();
    expect(actions).toEqual([NotificationActionId.Ack]);
  });

  it("labels an ack Acknowledge when the server serves it so, whatever the page's permissions", async () => {
    pageState.data = { effectivePermissions: [] };

    await render(NotificationItem, { notification: alert(NotificationLabel.Acknowledge) });

    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toBeVisible();
    expect(page.getByRole("button", { name: "Mute for me" }).elements()).toHaveLength(0);
  });
});

describe("NotificationItem forecast notice", () => {
  function forecastNotice(metadata?: Record<string, unknown>): InAppNotificationDto {
    return {
      id: "n2",
      type: InAppNotificationType.AlertUnevaluable,
      urgency: NotificationUrgency.Urgent,
      title: "Low soon",
      subtitle: NotificationLabel.AlertForecastOffSubtitle,
      createdAt: new Date().toISOString(),
      shownInBell: true,
      raisedOnDevice: true,
      metadata,
    } as InAppNotificationDto;
  }

  afterEach(() => {
    pageState.data = {};
  });

  it("names the missing setting and links to where it is set", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(NotificationItem, {
      notification: forecastNotice({ missingSetting: MissingTherapySetting.InsulinActionTime }),
    });

    await expect.element(page.getByText("This rule uses the glucose forecast.")).toBeVisible();
    await expect
      .element(page.getByTestId("forecast-off"))
      .toMatchTextContent("Forecast off: no insulin action time set.");
    await expect
      .element(
        page.getByRole("link", {
          name: "Set a rapid-acting insulin and its action time in Devices.",
        })
      )
      .toHaveAttribute("href", expect.stringMatching(/\/setup\/devices$/));
  });

  it("says that the app that manages the profile did not send the setting, when the page can ask", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(NotificationItem, {
      notification: forecastNotice({ missingSetting: MissingTherapySetting.CarbRatio }),
      profileManager: () => ({ app: "MyLife", imported: false, profileName: "Default" }),
    });

    await expect
      .element(page.getByTestId("forecast-off"))
      .toMatchTextContent("MyLife manages this profile and did not send a carb ratio.");
  });

  it("only links to the profile where nothing can ask who manages it, as in the browser extension", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(NotificationItem, {
      notification: forecastNotice({ missingSetting: MissingTherapySetting.CarbRatio }),
    });

    await expect
      .element(page.getByRole("link", { name: "View the therapy profile." }))
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile$/));
  });

  it("words a notice that names no setting it knows with the label's own text", async () => {
    await render(NotificationItem, { notification: forecastNotice({ missingSetting: "max_iob" }) });

    await expect
      .element(
        page.getByText("there is no forecast because a therapy setting is not set", {
          exact: false,
        })
      )
      .toBeVisible();
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });
});

describe("NotificationItem urgency tint", () => {
  function raised(urgency: NotificationUrgency): InAppNotificationDto {
    return {
      id: "n3",
      type: InAppNotificationType.TeamRenamed,
      urgency,
      title: NotificationLabel.TeamRenamed,
      shownInBell: true,
      raisedOnDevice: false,
      createdAt: new Date().toISOString(),
      metadata: { oldName: "Clinic", newName: "Ward 4" },
    } as InAppNotificationDto;
  }

  function rowOf(text: string) {
    return page.getByText(text).element().closest("div.border-b");
  }

  it("draws an Info notification without the info tint", async () => {
    await render(NotificationItem, { notification: raised(NotificationUrgency.Info) });

    const row = rowOf("The team Clinic is now named Ward 4.");
    expect(row?.className).not.toContain("severity-info");
  });

  it("draws a Warn notification with the warn tint", async () => {
    await render(NotificationItem, { notification: raised(NotificationUrgency.Warn) });

    const row = rowOf("The team Clinic is now named Ward 4.");
    expect(row?.className).toContain("bg-severity-warn/10");
  });
});

describe("NotificationItem relay notice", () => {
  function relay(metadata: Record<string, unknown>): InAppNotificationDto {
    return {
      id: "n9",
      type: InAppNotificationType.SystemRelayEnding,
      urgency: NotificationUrgency.Warn,
      title: NotificationLabel.RelayEnding,
      shownInBell: true,
      raisedOnDevice: false,
      createdAt: new Date().toISOString(),
      metadata,
    } as InAppNotificationDto;
  }

  it("gives the stop date without saying it is still to come", async () => {
    await render(NotificationItem, {
      notification: relay({ GraceUntil: STOP, Ended: false, ServerAdmin: true }),
    });

    await expect
      .element(page.getByText(/Stop date for alerts that go through Nocturne Relay/))
      .toBeVisible();
    await expect.element(page.getByText(/Pay for the plan in your Nocturne account/)).toBeVisible();
  });

  it("says alerts are not sent once the plan ended, and asks an owner to tell the admin", async () => {
    await render(NotificationItem, {
      notification: relay({ GraceUntil: STOP, Ended: true, ServerAdmin: false }),
    });

    await expect
      .element(page.getByText(/Alerts that go through Nocturne Relay are not sent/))
      .toBeVisible();
    await expect.element(page.getByText(/Tell the admin of this server/)).toBeVisible();
  });
});

describe("NotificationItem fallback channel that does not work", () => {
  it("names the channel and what to do about it", async () => {
    await render(NotificationItem, {
      notification: {
        id: "n12",
        type: InAppNotificationType.SystemFallbackFailed,
        urgency: NotificationUrgency.Warn,
        title: NotificationLabel.FallbackFailed,
        shownInBell: true,
        raisedOnDevice: false,
        createdAt: new Date().toISOString(),
        metadata: { channelType: "webhook", destination: "hooks.example.org" },
      } as InAppNotificationDto,
    });

    await expect.element(page.getByText("A fallback channel does not work")).toBeVisible();
    await expect
      .element(page.getByText(/^\s*Webhook \(hooks\.example\.org\) did not get a message/))
      .toBeVisible();
  });
});

describe("NotificationItem relay outage", () => {
  function outage(metadata: Record<string, unknown>): InAppNotificationDto {
    const restored = metadata.Restored === true;
    return {
      id: "n10",
      type: InAppNotificationType.SystemRelayOutage,
      urgency: restored ? NotificationUrgency.Info : NotificationUrgency.Urgent,
      title: restored ? NotificationLabel.RelayRestored : NotificationLabel.RelayDown,
      shownInBell: true,
      raisedOnDevice: false,
      createdAt: new Date().toISOString(),
      metadata,
    } as InAppNotificationDto;
  }

  it("says why the relay does not send alerts and where they go instead", async () => {
    await render(NotificationItem, {
      notification: outage({
        Restored: false,
        Hold: "sends_failing",
        Since: STOP,
        Channels: ["in_app", "webhook"],
      }),
    });

    await expect.element(page.getByText("Nocturne Relay does not send alerts")).toBeVisible();
    await expect
      .element(page.getByText(/The last 3 sends through Nocturne Relay failed/))
      .toBeVisible();
    await expect
      .element(page.getByText(/Alerts go to these channels: In-app and Webhook/))
      .toBeVisible();
  });

  it("says the relay sends alerts again", async () => {
    await render(NotificationItem, {
      notification: outage({ Restored: true, Hold: "none", Since: STOP, Channels: [] }),
    });

    await expect.element(page.getByText("Nocturne Relay sends alerts again")).toBeVisible();
    await expect.element(page.getByText("Alerts go through Nocturne Relay again.")).toBeVisible();
  });
});

describe("NotificationItem for an alert", () => {
  const alert = (metBy: unknown, type = InAppNotificationType.AlertFiring) =>
    ({
      id: "n2",
      type,
      urgency: NotificationUrgency.Warn,
      title: "Low soon",
      subtitle: "95 ↘",
      createdAt: new Date().toISOString(),
      shownInBell: true,
      raisedOnDevice: false,
      metadata: { metBy },
    }) as InAppNotificationDto;

  it("says which forecast met it, and leaves out what it cannot read", async () => {
    await render(NotificationItem, {
      notification: alert([
        { leafId: 0, kind: "predicted", curve: "cob", offsetMinutes: 25, value: 62 },
        { leafId: 1, kind: "predicted", curve: "a_newer_curve", offsetMinutes: 5, value: 50 },
        "not a point",
      ]),
    });

    await expect.element(page.getByText("COB forecast: 62 mg/dL in 25 minutes")).toBeVisible();
    expect(page.getByTestId("alert-met-by").getByRole("listitem").elements()).toHaveLength(1);
  });

  it("says nothing without met points", async () => {
    await render(NotificationItem, { notification: alert(undefined) });

    await expect.element(page.getByText("Low soon")).toBeVisible();
    expect(page.getByTestId("alert-met-by").elements()).toHaveLength(0);
  });
});

describe("NotificationItem refused key notice", () => {
  it("shows each sender on a line of its own, as plain text, and links to the keys", async () => {
    await render(NotificationItem, {
      notification: {
        ...notice("stopped"),
        type: InAppNotificationType.ApiKeyRefused,
        title: NotificationLabel.KeyRefused,
        subtitle: NotificationLabel.KeyRefusedSubtitle,
        metadata: {
          refusedCount: 13,
          refusedKeys: [
            {
              count: 12,
              address: "203.0.113.7",
              app: "<b>xDrip+</b>",
              key: "revoked_key",
              label: "Kitchen tablet",
            },
            { count: 1, address: "203.0.113.8", app: null, key: "unknown_key", label: null },
          ],
        },
        actions: [
          {
            actionId: NotificationActionId.ManageKeys,
            label: NotificationLabel.ManageKeys,
            destination: NotificationDestination.ApiKeys,
          },
        ],
      },
    });

    await expect.element(page.getByText("Nocturne refused a key")).toBeVisible();
    const lines = page.getByText("Refused 12 times").element() as HTMLElement;
    expect(lines.innerText.split("\n").slice(1)).toEqual([
      "Refused 12 times: 203.0.113.7, <b>xDrip+</b>, revoked key Kitchen tablet",
      "Refused 1 time: 203.0.113.8, unknown key",
    ]);
    await expect
      .element(page.getByRole("link", { name: "Manage keys" }))
      .toHaveAttribute("href", expect.stringMatching(/connectors#api-tokens-section$/));
  });
});
