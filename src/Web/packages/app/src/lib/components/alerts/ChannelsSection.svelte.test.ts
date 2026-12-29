import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { flushSync, type ComponentProps } from "svelte";
import {
  AlertChannelState,
  AlertRuleSeverity,
  ChannelStatus,
  ChannelType,
  ChannelUnavailableReason,
  RelayChannelRequirement,
} from "@nocturne/api-client";
import type {
  AlertRuleChannelResponse,
  ChannelStatusResponse,
  DeviceCapabilityCatalog,
  InAppRecipientResponse,
} from "@nocturne/api-client";
import type { ChannelDef } from "./types";
import { page as pageState } from "$app/state";
import { formatMediumDate } from "#lib/utils/formatting.js";

const ME = "0199a1b2-0000-7000-8000-000000000001";
const ALEX = "0199a1b2-0000-7000-8000-00000000000a";
const SAM = "0199a1b2-0000-7000-8000-00000000000b";

// Mock the generated remote queries before importing the component. The
// component reads `.current` and `.error` reactively; `catalogCurrent` stays
// undefined to model the catalog request not having resolved yet, and
// `catalogError` set with `catalogCurrent` undefined models a failed query.
// `statusCurrent` models the same two states for the channel-status query.
let catalogCurrent: DeviceCapabilityCatalog | undefined;
let catalogError: Error | undefined;
let statusCurrent: ChannelStatusResponse | undefined;
let statusError: Error | undefined;

const statusRefreshed = vi.fn();

let linkedCurrent: { platforms: string[] } | undefined;
let linkedError: Error | undefined;

vi.mock("#lib/api/generated/linkedPlatforms.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getLinkedPlatforms: () => remoteQuery(() => linkedCurrent, { error: () => linkedError }),
  };
});

vi.mock("#lib/api/generated/systems.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getChannelStatuses: () =>
      remoteQuery(() => statusCurrent, {
        error: () => statusError,
        refresh: () => statusRefreshed(),
      }),
  };
});

vi.mock("#lib/api/generated/clientDevices.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getCapabilityCatalog: () => remoteQuery(() => catalogCurrent, { error: () => catalogError }),
  };
});

let recipientsCurrent: InAppRecipientResponse[] | undefined;
const getInAppRecipients = vi.fn();

const keepChannel = vi.fn();
const classifyRelayChannelRequirement = vi.fn();

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getInAppRecipients: () => {
      getInAppRecipients();
      return remoteQuery(() => recipientsCurrent);
    },
    keepChannel: remoteCommand((args) => keepChannel(args)),
    classifyRelayChannelRequirement: remoteCommand((args) => classifyRelayChannelRequirement(args)),
  };
});

import ChannelsSection from "./ChannelsSection.svelte";
import { CHANNEL_META } from "./channelMeta";
import { defaultPayload, toChannelDef } from "./types";

const FOLLOW_UPS = "Also send a message when the alert ends or is acknowledged";

/** Mirrors the server's UserSupplied destination modes. */
const REQUIRES_DESTINATION = new Set<ChannelType>([
  ChannelType.Webhook,
  ChannelType.DiscordChannel,
  ChannelType.SlackChannel,
  ChannelType.TelegramGroup,
  ChannelType.ResendEmail,
]);

function loadedStatuses(notOffered: ChannelType[] = []): ChannelStatusResponse {
  return {
    channels: CHANNEL_META.map((m) => ({
      channelType: m.type,
      status: ChannelStatus.Available,
      offered: !notOffered.includes(m.type),
      requiresDestination: REQUIRES_DESTINATION.has(m.type),
      requiresLink: false,
    })),
  };
}

const catalog: DeviceCapabilityCatalog = {
  kinds: ["companion", "prelude"],
  capabilities: [
    {
      key: "notify",
      label: "Send a notification",
      requiredScope: "device.notify",
      kinds: ["prelude", "companion"],
      isHardware: false,
    },
  ],
};

// The Device picker item's accessible name includes its description text.
const deviceItem = () => page.getByRole("menuitem", { name: /actuation intent/i });

describe("ChannelsSection", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    linkedCurrent = { platforms: [] };
    linkedError = undefined;
    catalogCurrent = undefined;
    catalogError = undefined;
    statusCurrent = loadedStatuses();
    statusError = undefined;
    recipientsCurrent = [
      { subjectId: ME, name: "Jo", canReceive: true },
      { subjectId: ALEX, name: "Alex", canReceive: true },
      { subjectId: SAM, name: "Sam", canReceive: true },
    ];
    pageState.data = {
      effectivePermissions: ["alerts.readwrite"],
      user: { subjectId: ME },
    } as unknown as typeof pageState.data;
  });

  function inApp(over: Partial<ChannelDef> = {}): ChannelDef {
    return {
      _uid: "in-app",
      channelType: ChannelType.InApp,
      destination: "",
      destinationLabel: "",
      ...over,
    };
  }

  it("shows the member an in-app channel is sent to", async () => {
    const channels = $state<ChannelDef[]>([inApp({ destination: SAM })]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByTestId("in-app-recipient-trigger")).toMatchTextContent("Sam");
  });

  it("sends a new in-app channel to whoever saves the rule", async () => {
    const channels = $state<ChannelDef[]>([inApp()]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByTestId("in-app-recipient-trigger")).toMatchTextContent("Me");
  });

  it("shows a channel routed to the caller as Me and lists the caller once", async () => {
    const channels = $state<ChannelDef[]>([inApp({ destination: ME })]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByTestId("in-app-recipient-trigger")).toMatchTextContent("Me");
    await page.getByTestId("in-app-recipient-trigger").click();
    await expect.element(page.getByRole("option", { name: "Alex" })).toBeVisible();
    expect(page.getByRole("option", { name: "Jo" }).elements()).toHaveLength(0);
  });

  it("warns that a channel whose recipient cannot receive goes to the saver", async () => {
    const departed = "0199a1b2-0000-7000-8000-00000000000c";
    const channels = $state<ChannelDef[]>([
      inApp({
        destination: departed,
        storedDestination: departed,
        recipient: { subjectId: departed, canReceive: false },
        state: AlertChannelState.NoRecipient,
        memberName: "Alex",
      }),
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect
      .element(page.getByTestId("in-app-recipient-trigger"))
      .toMatchTextContent("Unavailable member");
    await expect
      .element(page.getByText("This channel has no recipient. Alex cannot receive it."))
      .toBeVisible();
    await expect
      .element(page.getByText("Saving the rule sends this channel to you."))
      .toBeVisible();
    expect(page.getByText(/has no recipient/i).elements()).toHaveLength(1);
  });

  it("warns about a stored channel that names no one instead of showing Me", async () => {
    const channels = $state<ChannelDef[]>([
      inApp({
        destination: "",
        storedDestination: "",
        recipient: { subjectId: undefined, canReceive: false },
        state: AlertChannelState.NoRecipient,
      }),
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect
      .element(page.getByTestId("in-app-recipient-trigger"))
      .toMatchTextContent("No recipient");
    await expect.element(page.getByText("This channel has no recipient.")).toBeVisible();
    expect(page.getByText(/has no recipient/i).elements()).toHaveLength(1);
  });

  it("routes an in-app channel to the member picked", async () => {
    const channels = $state<ChannelDef[]>([inApp()]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByTestId("in-app-recipient-trigger").click();
    await page.getByRole("option", { name: "Alex" }).click();

    expect(channels[0].destination).toBe(ALEX);
  });

  it("does not ask for recipients without an in-app channel or the right to edit", async () => {
    const noInApp = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels: noInApp, severity: AlertRuleSeverity.Warning });
    expect(getInAppRecipients).not.toHaveBeenCalled();

    pageState.data = { effectivePermissions: ["alerts.read"] } as unknown as typeof pageState.data;
    const readOnly = $state<ChannelDef[]>([inApp()]);
    await render(ChannelsSection, { channels: readOnly, severity: AlertRuleSeverity.Warning });
    expect(getInAppRecipients).not.toHaveBeenCalled();
  });

  it("asks for a channel only from a reader who can change the rule", async () => {
    const add = () => page.getByText("Add at least one to receive this alert.");
    const channels = $state<ChannelDef[]>([]);
    const { unmount } = await render(ChannelsSection, {
      channels,
      severity: AlertRuleSeverity.Warning,
    });
    await expect.element(add()).toBeVisible();
    unmount();

    pageState.data = { effectivePermissions: ["alerts.read"] } as unknown as typeof pageState.data;
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });
    await expect.element(page.getByText("No channels configured")).toBeVisible();
    expect(add().elements()).toHaveLength(0);
  });

  it("lets a webhook, and only a webhook, get end and acknowledge messages", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "a",
        channelType: ChannelType.Webhook,
        destination: "https://receiver.example.com/a",
      },
      { _uid: "b", channelType: ChannelType.ResendEmail, destination: "a@example.test" },
    ]);
    await render(ChannelsSection, {
      channels,
      severity: AlertRuleSeverity.Warning,
      ruleId: "rule-1",
    });

    const followUps = page.getByRole("switch", { name: FOLLOW_UPS });
    await expect.element(followUps).not.toBeChecked();
    expect(followUps.elements()).toHaveLength(1);

    await followUps.click();
    await expect.element(followUps).toBeChecked();
    expect(channels.map((c) => c.sendsFollowUps)).toEqual([true, undefined]);
  });

  describe("for a reader who cannot change the rule", () => {
    const stored = (over: Partial<ChannelDef>): ChannelDef => ({
      _uid: "stored",
      id: "channel-1",
      channelType: ChannelType.ResendEmail,
      destination: "",
      storedDestination: over.destination ?? "",
      destinationLabel: "",
      ...over,
    });

    async function show(channel: ChannelDef) {
      const channels = $state<ChannelDef[]>([channel]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Warning,
        ruleId: "rule-1",
      });
    }

    beforeEach(() => {
      pageState.data = {
        effectivePermissions: ["alerts.read"],
        user: { subjectId: ME },
      } as unknown as typeof pageState.data;
    });

    it("does not call a stored email channel not linked, with or without a state", async () => {
      for (const state of [undefined, AlertChannelState.Active]) {
        const channels = $state<ChannelDef[]>([stored({ destination: "a@example.test", state })]);
        const { unmount } = await render(ChannelsSection, { channels, ruleId: "rule-1" });
        await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
        expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
        unmount();
      }
    });

    it("shows whether a webhook gets end and acknowledge messages", async () => {
      await show(stored({ channelType: ChannelType.Webhook, sendsFollowUps: true }));
      await expect.element(page.getByRole("switch", { name: FOLLOW_UPS })).toBeChecked();
    });

    describe("who was not sent the destination", () => {
      const withheld = (channel: AlertRuleChannelResponse) =>
        show(toChannelDef({ id: "channel-1", state: AlertChannelState.Active, ...channel }));

      it("shows no address field and asks for no address, for any kind that has one", async () => {
        for (const channelType of REQUIRES_DESTINATION) {
          const channels = $state<ChannelDef[]>([
            toChannelDef({ id: "channel-1", channelType, destinationLabel: "Family" }),
          ]);
          const { unmount } = await render(ChannelsSection, { channels, ruleId: "rule-1" });
          await expect.element(page.getByLabelText("Label (optional)")).toHaveValue("Family");
          expect(page.getByText(/is required/).elements()).toHaveLength(0);
          expect(document.querySelector("#channel-dest-0")).toBeNull();
          unmount();
        }
      });

      it("says Me only for an in-app channel that goes to the reader", async () => {
        await withheld({ channelType: ChannelType.InApp, goesToCaller: true });
        await expect
          .element(page.getByTestId("in-app-recipient-trigger"))
          .toMatchTextContent(/^\s*Me\s*$/);
      });

      it("does not say Me for an in-app channel that goes to another member", async () => {
        await withheld({ channelType: ChannelType.InApp, goesToCaller: false });
        await expect
          .element(page.getByTestId("in-app-recipient-trigger"))
          .toMatchTextContent(/^\s*Member\s*$/);
      });

      it("says that an in-app channel that cannot send has no recipient", async () => {
        await withheld({
          channelType: ChannelType.InApp,
          goesToCaller: false,
          state: AlertChannelState.NoRecipient,
        });
        await expect
          .element(page.getByTestId("in-app-recipient-trigger"))
          .toMatchTextContent("No recipient");
      });

      it("does not name a URL field that is not shown beside a webhook's secret", async () => {
        await withheld({ channelType: ChannelType.Webhook, hasSecret: true });
        await expect.element(page.getByLabelText("Signing secret (optional)")).toBeVisible();
        expect(page.getByText(/Changing the URL above/).elements()).toHaveLength(0);
      });
    });

    it("does not say that a direct message goes to an account the reader linked", async () => {
      await show(stored({ channelType: ChannelType.DiscordDm }));

      await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
      expect(page.getByText(/you linked/i).elements()).toHaveLength(0);
      expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
    });

    it("says that an in-app channel has no recipient, and not that saving changes it", async () => {
      await show(
        stored({
          channelType: ChannelType.InApp,
          destination: SAM,
          recipient: null,
          state: AlertChannelState.NoRecipient,
        })
      );

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent("This channel has no recipient.");
      await expect
        .element(page.getByTestId("in-app-recipient-trigger"))
        .toMatchTextContent("Unavailable member");
      expect(page.getByText(/Shown in this person's/).elements()).toHaveLength(0);
      expect(page.getByText(/Saving the rule sends/).elements()).toHaveLength(0);
    });

    it("does not show an in-app channel that names no one as the reader's", async () => {
      await show(
        stored({
          channelType: ChannelType.InApp,
          recipient: null,
          state: AlertChannelState.NoRecipient,
        })
      );

      await expect
        .element(page.getByTestId("in-app-recipient-trigger"))
        .toMatchTextContent("No recipient");
    });

    it("shows a working in-app channel to another person without a warning", async () => {
      await show(
        stored({
          channelType: ChannelType.InApp,
          destination: SAM,
          recipient: null,
          state: AlertChannelState.Active,
        })
      );

      await expect
        .element(page.getByTestId("in-app-recipient-trigger"))
        .toMatchTextContent("Member");
      expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
    });
  });

  it("disables every option until the channel-status query resolves", async () => {
    statusCurrent = undefined;
    const channels = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByRole("button", { name: "Add channel" }).click();

    await expect
      .element(page.getByRole("menuitem", { name: /POST to a custom URL/i }))
      .toBeDisabled();
    expect(channels).toHaveLength(0);
  });

  it("omits a channel kind the API does not offer", async () => {
    statusCurrent = loadedStatuses([ChannelType.SlackChannel]);
    const channels = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByRole("button", { name: "Add channel" }).click();

    await expect
      .element(page.getByRole("menuitem", { name: /POST to a custom URL/i }))
      .toBeVisible();
    expect(
      page.getByRole("menuitem", { name: /Post to a Slack channel/i }).elements()
    ).toHaveLength(0);
  });

  it("flags a Slack channel destination that is not a channel ID", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "slack",
        channelType: ChannelType.SlackChannel,
        destination: "#general",
        destinationLabel: "",
      },
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText("A channel ID starts with C, G or D.")).toBeVisible();
  });

  it("asks for no destination on a DM the server resolves from the linked identity", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "slack-dm",
        channelType: ChannelType.SlackDm,
        destination: "",
        destinationLabel: "",
      },
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText("Sent to the Slack account you linked.")).toBeVisible();
    expect(page.getByLabelText("Channel ID").elements()).toHaveLength(0);
  });

  it("says only the state for a stored direct message that has no recipient", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "slack-dm",
        channelType: ChannelType.SlackDm,
        state: AlertChannelState.NoRecipient,
        destination: "",
        storedDestination: "",
        destinationLabel: "",
      },
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText("This channel has no recipient.")).toBeVisible();
    expect(page.getByText(/account you linked/i).elements()).toHaveLength(0);
    expect(page.getByLabelText("Channel ID").elements()).toHaveLength(0);
  });

  it("disables the Device option while the capability catalog is not loaded", async () => {
    const channels = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByRole("button", { name: "Add channel" }).click();

    await expect.element(deviceItem()).toBeDisabled();
    await expect.element(page.getByText("Loading", { exact: true })).toBeVisible();
    expect(channels).toHaveLength(0);
  });

  it("shows Unavailable and keeps the Device option disabled when the catalog query fails", async () => {
    catalogError = new Error("catalog fetch failed");
    const channels = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByRole("button", { name: "Add channel" }).click();

    await expect.element(deviceItem()).toBeDisabled();
    await expect.element(page.getByText("Unavailable", { exact: true })).toBeVisible();
    expect(page.getByText("Loading", { exact: true }).elements()).toHaveLength(0);
    expect(channels).toHaveLength(0);
  });

  it("flags a Discord channel destination that is not a channel ID", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "discord",
        channelType: ChannelType.DiscordChannel,
        destination: "https://discord.com/api/webhooks/1/abc",
        destinationLabel: "",
      },
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText("A channel ID is 17-20 digits.")).toBeVisible();
  });

  it("shows the channel-ID hint once the Discord destination is a snowflake", async () => {
    const channels = $state<ChannelDef[]>([
      {
        _uid: "discord",
        channelType: ChannelType.DiscordChannel,
        destination: "1234567890123456789",
        destinationLabel: "",
      },
    ]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText(/Copy Channel ID/)).toBeVisible();
    expect(page.getByText("A channel ID is 17-20 digits.").elements()).toHaveLength(0);
  });

  it("adds a device channel seeded from the catalog once it has loaded", async () => {
    catalogCurrent = catalog;
    const channels = $state<ChannelDef[]>([]);
    await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

    await page.getByRole("button", { name: "Add channel" }).click();
    await expect.element(deviceItem()).not.toBeDisabled();
    await deviceItem().click();
    flushSync();

    expect(channels).toHaveLength(1);
    expect(channels[0].destination).toBe("companion");
    expect(channels[0].metadata?.capabilities).toContain("notify");
  });

  describe("channel state", () => {
    const STOP = "2026-12-01T00:00:00Z";
    const date = formatMediumDate(STOP);
    const KEEP = { name: "Keep this channel" };

    function webhook(over: Partial<ChannelDef> = {}): ChannelDef {
      return {
        _uid: "webhook",
        id: "channel-1",
        channelType: ChannelType.Webhook,
        destination: "https://example.test/hook",
        storedDestination: over.destination ?? "https://example.test/hook",
        destinationLabel: "",
        typedIn: true,
        ...over,
      };
    }

    async function showing(
      channel: ChannelDef,
      props: Pick<ComponentProps<typeof ChannelsSection>, "ruleId" | "onKeep"> = {
        ruleId: "rule-1",
      }
    ) {
      const channels = $state<ChannelDef[]>([channel]);
      await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning, ...props });
      await expect.element(page.getByText("Webhook", { exact: true })).toBeVisible();
      return channels;
    }

    it("states a stopped channel with the member who added it", async () => {
      await showing(
        webhook({ state: AlertChannelState.Stopped, stopsAt: STOP, addedByName: "Alex" })
      );

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent(`This channel stopped on ${date}. Alex added it.`);
    });

    it("states a stopped channel when no one is known to have added it", async () => {
      await showing(webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent(`This channel stopped on ${date}.`);
      expect(page.getByText(/added it/).elements()).toHaveLength(0);
    });

    it("states a channel with no recipient and the member it goes to", async () => {
      await showing(webhook({ state: AlertChannelState.NoRecipient, memberName: "Sam" }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent("This channel has no recipient. Sam cannot receive it.");
    });

    it("states a channel with no recipient and no known member", async () => {
      await showing(webhook({ state: AlertChannelState.NoRecipient }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent("This channel has no recipient.");
      expect(page.getByText(/cannot receive it/).elements()).toHaveLength(0);
    });

    it("states, quietly, the date an active channel stops", async () => {
      await showing(
        webhook({ state: AlertChannelState.Active, stopsAt: STOP, addedByName: "Alex" })
      );

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent(`This channel stops on ${date}. Alex added it.`);
      await expect.element(page.getByTestId("channel-state")).toHaveClass(/text-muted-foreground/);
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("states an active channel that stops without naming who added it", async () => {
      await showing(webhook({ state: AlertChannelState.Active, stopsAt: STOP }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent(`This channel stops on ${date}.`);
    });

    it("ties the line to its channel for a screen reader", async () => {
      await showing(webhook({ state: AlertChannelState.NoRecipient }));

      await expect
        .element(page.getByRole("group", { name: "Webhook" }))
        .toHaveAccessibleDescription("This channel has no recipient.");
    });

    it("states a stopped channel that has no stop date", async () => {
      await showing(webhook({ state: AlertChannelState.Stopped }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent("This channel has stopped.");
    });

    it("states a state the web does not know as a channel that does not send", async () => {
      await showing(webhook({ state: "suspended" as AlertChannelState }));

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent("This channel does not send.");
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("gives a stored channel the state line and no platform link hint", async () => {
      const channels = $state<ChannelDef[]>([
        {
          _uid: "tg",
          id: "channel-9",
          channelType: ChannelType.TelegramDm,
          destination: "-100",
          storedDestination: "-100",
          destinationLabel: "",
          state: AlertChannelState.NoRecipient,
        },
      ]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Warning,
        ruleId: "rule-1",
      });

      await expect.element(page.getByTestId("channel-state")).toBeVisible();
      expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
    });

    it("still says a new channel's platform is not linked", async () => {
      const channels = $state<ChannelDef[]>([
        {
          _uid: "tg-new",
          channelType: ChannelType.TelegramDm,
          destination: "",
          destinationLabel: "",
        },
      ]);
      await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

      await expect.element(page.getByText(/Telegram not linked/)).toBeVisible();
    });

    it("says in the channel menu how to link an account of each platform", async () => {
      const channels = $state<ChannelDef[]>([]);
      await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });
      await page.getByRole("button", { name: "Add channel" }).click();

      for (const step of [
        "Discord not linked. Link it in your settings, under Chat accounts",
        "Telegram not linked. Send /connect to the Nocturne bot in Telegram",
        "WhatsApp not linked. Send /connect to the Nocturne WhatsApp number",
      ]) {
        await expect.element(page.getByTitle(step)).toBeInTheDocument();
      }
    });

    it.each([
      ["before the API has answered", undefined],
      ["when the read failed", new Error("offline")],
    ])("does not say that a platform is not linked %s", async (_when, error) => {
      linkedCurrent = undefined;
      linkedError = error;
      const channels = $state<ChannelDef[]>([
        {
          _uid: "tg-new",
          channelType: ChannelType.TelegramDm,
          destination: "",
          destinationLabel: "",
        },
      ]);
      await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

      await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
      expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
      await page.getByRole("button", { name: "Add channel" }).click();
      await expect.element(page.getByRole("menuitem", { name: /Telegram DM/ })).toBeVisible();
      expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
      expect(page.getByTitle(/not linked/i).elements()).toHaveLength(0);
    });

    it("does not call an email channel not linked to an editor, new or stored", async () => {
      for (const id of [undefined, "channel-9"]) {
        const channels = $state<ChannelDef[]>([
          {
            _uid: "email",
            id,
            channelType: ChannelType.ResendEmail,
            destination: "a@example.test",
            destinationLabel: "",
          },
        ]);
        const { unmount } = await render(ChannelsSection, { channels });
        await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
        expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
        unmount();
      }
    });

    describe("for a stored channel whose state the API does not send", () => {
      const NO_STATE = null as unknown as undefined;

      it("says nothing about a direct message, neither its link nor its account", async () => {
        const channels = $state<ChannelDef[]>([
          toChannelDef({ id: "stored", channelType: ChannelType.TelegramDm, state: NO_STATE }),
        ]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

        await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
        expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
        expect(page.getByText(/you linked/i).elements()).toHaveLength(0);
        expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
      });

      it("does not say that an in-app channel does not send", async () => {
        const channels = $state<ChannelDef[]>([
          toChannelDef({
            id: "stored",
            channelType: ChannelType.InApp,
            destination: SAM,
            state: NO_STATE,
          }),
        ]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

        await expect
          .element(page.getByTestId("in-app-recipient-trigger"))
          .toMatchTextContent("Sam");
        expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
      });
    });

    describe("for email on a server with no mail service", () => {
      beforeEach(() => {
        statusCurrent = {
          channels: loadedStatuses().channels?.map((c) =>
            c.channelType === ChannelType.ResendEmail
              ? {
                  ...c,
                  status: ChannelStatus.Unavailable,
                  reason: ChannelUnavailableReason.AdapterNotConfigured,
                }
              : c
          ),
        };
      });

      it.each([
        ["new", {}],
        [
          "stored",
          {
            id: "stored",
            storedDestination: "someone@example.com",
            state: AlertChannelState.Active,
          },
        ],
      ])("says that a %s channel delivers nothing", async (_kind, over) => {
        const channels = $state<ChannelDef[]>([
          {
            _uid: "email",
            channelType: ChannelType.ResendEmail,
            destination: "someone@example.com",
            destinationLabel: "",
            ...over,
          },
        ]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

        await expect
          .element(
            page.getByText(
              "Email is not set up on this server, or it did not start. This channel sends nothing."
            )
          )
          .toBeVisible();
      });

      it("marks email in the list of channels to add", async () => {
        const channels = $state<ChannelDef[]>([]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

        await page.getByRole("button", { name: "Add channel" }).click();
        await expect.element(page.getByRole("menuitem", { name: /Unavailable/ })).toBeVisible();
        expect(page.getByRole("menuitem", { name: /Unavailable/ }).elements()).toHaveLength(1);
      });
    });

    describe("for a kind the server does not deliver now", () => {
      const NOT_SET_UP = ChannelUnavailableReason.AdapterNotConfigured;
      const STALE = "The Nocturne bot does not respond now. Alerts to this channel may not arrive.";
      const RELAY = "This channel uses Nocturne Relay, which does not send alerts now.";

      function reports(type: ChannelType, reason: ChannelUnavailableReason) {
        statusCurrent = {
          channels: loadedStatuses().channels?.map((c) =>
            c.channelType === type ? { ...c, reason } : c
          ),
        };
      }

      async function showChannel(channelType: ChannelType, over: Partial<ChannelDef> = {}) {
        const channels = $state<ChannelDef[]>([
          { _uid: "one", channelType, destination: "x", destinationLabel: "", ...over },
        ]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });
        await expect.element(page.getByLabelText("Label (optional)")).toBeVisible();
      }

      const warning = () => page.getByTestId("channel-unavailable");

      it.each([
        [ChannelType.DiscordDm, "Discord"],
        [ChannelType.DiscordChannel, "Discord"],
        [ChannelType.SlackDm, "Slack"],
        [ChannelType.SlackChannel, "Slack"],
        [ChannelType.TelegramDm, "Telegram"],
        [ChannelType.TelegramGroup, "Telegram"],
        [ChannelType.WhatsAppDm, "WhatsApp"],
      ])("says that the platform of a %s channel is not set up", async (type, platform) => {
        reports(type, NOT_SET_UP);
        await showChannel(type);

        const text = `${platform} is not set up on this server, or it did not start. This channel sends nothing.`;
        await expect.element(warning()).toHaveTextContent(text);
        await expect
          .element(page.getByRole("group", { name: /./ }).first())
          .toHaveAccessibleDescription(text);
        // No account can be linked on a platform the server does not have.
        expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
      });

      it.each([
        ["bot does not respond", ChannelUnavailableReason.HeartbeatStale, STALE],
        ["relay does not deliver", ChannelUnavailableReason.RelayUnavailable, RELAY],
      ])("says that the %s, on the channel and in the menu", async (_what, reason, text) => {
        reports(ChannelType.SlackChannel, reason);
        await showChannel(ChannelType.SlackChannel);

        await expect.element(warning()).toHaveTextContent(text);
        await page.getByRole("button", { name: "Add channel" }).click();
        await expect
          .element(page.getByRole("menuitem", { name: /Post to a Slack channel/ }))
          .toMatchTextContent(text);
        expect(page.getByRole("menuitem", { name: /does not/ }).elements()).toHaveLength(1);
      });

      it("says once that the relay does not deliver on a stored channel", async () => {
        reports(ChannelType.SlackChannel, ChannelUnavailableReason.RelayUnavailable);
        await showChannel(ChannelType.SlackChannel, {
          id: "stored",
          storedDestination: "x",
          state: AlertChannelState.RelayUnavailable,
        });

        await expect.element(page.getByTestId("channel-state")).toMatchTextContent(RELAY);
        expect(warning().elements()).toHaveLength(0);
      });

      it("describes a stored channel by the warning and by its own state", async () => {
        reports(ChannelType.SlackChannel, NOT_SET_UP);
        await showChannel(ChannelType.SlackChannel, {
          id: "stored",
          storedDestination: "x",
          state: AlertChannelState.Stopped,
        });

        await expect
          .element(page.getByRole("group", { name: /./ }).first())
          .toHaveAccessibleDescription(
            "Slack is not set up on this server, or it did not start. This channel sends nothing. This channel has stopped."
          );
      });

      it.each([
        ["stopped", { id: "s", storedDestination: "x", state: AlertChannelState.Stopped }],
        [
          "without a recipient",
          { id: "s", storedDestination: "x", state: AlertChannelState.NoRecipient },
        ],
        ["new and not linked", {}],
      ])("promises no fallback for a relay channel that is %s", async (_what, over) => {
        reports(ChannelType.DiscordDm, ChannelUnavailableReason.RelayUnavailable);
        await showChannel(ChannelType.DiscordDm, over);

        await expect.element(warning()).toHaveTextContent(RELAY);
        expect(page.getByText(/fallback/i).elements()).toHaveLength(0);
      });

      it("reads the statuses again when the reader comes back to the page", async () => {
        reports(ChannelType.SlackChannel, ChannelUnavailableReason.NotReportedYet);
        await showChannel(ChannelType.SlackChannel);
        expect(warning().elements()).toHaveLength(0);

        document.dispatchEvent(new Event("visibilitychange"));

        expect(statusRefreshed).toHaveBeenCalledOnce();
      });

      it("reads the statuses again each minute while the page is open", async () => {
        const interval = vi.spyOn(globalThis, "setInterval");
        await showChannel(ChannelType.SlackChannel);
        const everyMinute = interval.mock.calls.filter(([, ms]) => ms === 60_000);
        interval.mockRestore();

        expect(everyMinute).toHaveLength(1);
        (everyMinute[0][0] as () => void)();
        expect(statusRefreshed).toHaveBeenCalledOnce();
      });

      it("marks a platform that is not set up in the menu, and does not ask to link it", async () => {
        reports(ChannelType.TelegramDm, NOT_SET_UP);
        const channels = $state<ChannelDef[]>([]);
        await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

        await page.getByRole("button", { name: "Add channel" }).click();
        const item = page.getByRole("menuitem", { name: /Telegram DM/ });
        await expect.element(item).toMatchTextContent("Unavailable");
        await expect.element(item).not.toMatchTextContent("Not linked");
        await expect.element(item).not.toHaveAttribute("title");
      });

      it.each([
        [
          "the bot has not reported yet",
          () => reports(ChannelType.SlackChannel, ChannelUnavailableReason.NotReportedYet),
        ],
        ["the statuses load", () => (statusCurrent = undefined)],
        [
          "the statuses could not be read",
          () => {
            statusCurrent = undefined;
            statusError = new Error("offline");
          },
        ],
      ])("says nothing while %s", async (_when, given) => {
        given();
        await showChannel(ChannelType.SlackChannel);

        expect(warning().elements()).toHaveLength(0);
        await page.getByRole("button", { name: "Add channel" }).click();
        await expect
          .element(page.getByRole("menuitem", { name: /Post to a Slack channel/ }))
          .toBeVisible();
        expect(page.getByTestId("channel-option-unavailable").elements()).toHaveLength(0);
      });
    });

    it("states nothing for a channel with no state", async () => {
      await showing(webhook());

      expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("states nothing for an active channel that does not stop", async () => {
      await showing(webhook({ state: AlertChannelState.Active }));

      expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
    });

    it("offers to keep a stopped channel, and shows what the API answers", async () => {
      keepChannel.mockResolvedValue({
        channels: [
          {
            id: "channel-1",
            state: AlertChannelState.Active,
            stopsAt: "2027-03-01T00:00:00Z",
            addedByName: "Jo",
          },
        ],
      });
      const channels = await showing(
        webhook({ state: AlertChannelState.Stopped, stopsAt: STOP, addedByName: "Alex" })
      );

      await page.getByRole("button", KEEP).click();

      await expect
        .element(page.getByTestId("channel-state"))
        .toMatchTextContent(
          `This channel stops on ${formatMediumDate("2027-03-01T00:00:00Z")}. Jo added it.`
        );
      expect(keepChannel).toHaveBeenCalledWith({ ruleId: "rule-1", channelId: "channel-1" });
      expect(channels[0].state).toBe(AlertChannelState.Active);
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("keeps a channel that several rules share through its owner, not on one rule", async () => {
      const onKeep = vi.fn().mockResolvedValue([
        { id: "another", state: AlertChannelState.Stopped },
        { id: "channel-1", state: AlertChannelState.Active },
      ]);
      const channels = await showing(webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }), {
        onKeep,
      });

      await page.getByRole("button", KEEP).click();

      await expect.element(page.getByTestId("channel-state")).not.toBeInTheDocument();
      expect(onKeep).toHaveBeenCalledWith("channel-1");
      expect(keepChannel).not.toHaveBeenCalled();
      expect(channels[0].state).toBe(AlertChannelState.Active);
    });

    it("starts every row the answer to a keep says is started", async () => {
      const onKeep = vi.fn().mockResolvedValue([
        { id: "channel-1", state: AlertChannelState.Active },
        { id: "channel-2", state: AlertChannelState.Active },
      ]);
      const stoppedAt = { state: AlertChannelState.Stopped, stopsAt: STOP };
      const channels = $state([
        webhook(stoppedAt),
        webhook({ ...stoppedAt, _uid: "copy", id: "channel-2" }),
      ]);
      render(ChannelsSection, { channels, onKeep });

      await page.getByRole("button", KEEP).first().click();

      await expect.element(page.getByTestId("channel-state")).not.toBeInTheDocument();
      expect(onKeep).toHaveBeenCalledOnce();
    });

    it("says when keeping a channel failed and leaves it stopped", async () => {
      keepChannel.mockRejectedValue(new Error("Only a member can keep a channel."));
      await showing(webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }));

      await page.getByRole("button", KEEP).click();

      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(page.getByRole("button", KEEP)).toBeVisible();
    });

    describe("once another destination is typed", () => {
      const STORED = "https://example.test/hook";
      const OTHER = "https://other.example.test/hook";
      const url = () => page.getByRole("textbox", { name: "Webhook URL" });
      const stopped = () => webhook({ state: AlertChannelState.Stopped, stopsAt: STOP });

      it("states nothing and keeps nothing, until the stored one is typed again", async () => {
        await showing(stopped());
        await expect.element(page.getByRole("button", KEEP)).toBeVisible();

        await url().fill(OTHER);
        await expect.element(page.getByTestId("channel-state")).not.toBeInTheDocument();
        expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);

        await url().fill(STORED);
        await expect
          .element(page.getByTestId("channel-state"))
          .toHaveTextContent(`This channel stopped on ${date}.`);
        await expect.element(page.getByRole("button", KEEP)).toBeVisible();
      });

      it("puts the answer to a slow keep on the stored destination only", async () => {
        let answer: (kept: unknown) => void = () => {};
        keepChannel.mockReturnValue(new Promise((resolve) => (answer = resolve)));
        await showing(stopped());

        await page.getByRole("button", KEEP).click();
        await url().fill(OTHER);
        answer({
          channels: [{ id: "channel-1", state: AlertChannelState.Active, stopsAt: STOP }],
        });
        await new Promise((resolve) => setTimeout(resolve, 0));
        flushSync();
        expect(page.getByTestId("channel-state").elements()).toHaveLength(0);

        await url().fill(STORED);
        await expect
          .element(page.getByTestId("channel-state"))
          .toHaveTextContent(`This channel stops on ${date}.`);
      });
    });

    it("stops saying that a webhook's secret is saved once its URL changes", async () => {
      await showing(webhook({ hasSecret: true }));
      const secret = page.getByLabelText("Signing secret (optional)");
      const remove = page.getByRole("button", { name: "Remove", exact: true });
      await expect.element(secret).toHaveAttribute("placeholder", "Saved. Type to replace");
      await expect.element(remove).toBeVisible();

      await page
        .getByRole("textbox", { name: "Webhook URL" })
        .fill("https://other.example.test/hook");

      await expect.element(secret).toHaveAttribute("placeholder", "Shared with your receiver");
      expect(remove.elements()).toHaveLength(0);
    });

    it("says nothing of the stored recipient once another member is picked", async () => {
      const channels = $state<ChannelDef[]>([
        inApp({
          id: "channel-2",
          destination: SAM,
          storedDestination: SAM,
          recipient: { subjectId: SAM, canReceive: false },
          state: AlertChannelState.NoRecipient,
        }),
      ]);
      render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning, ruleId: "rule-1" });
      await expect.element(page.getByTestId("channel-state")).toBeVisible();

      await page.getByTestId("in-app-recipient-trigger").click();
      await page.getByRole("option", { name: "Alex" }).click();

      await expect.element(page.getByTestId("in-app-recipient-trigger")).toHaveTextContent("Alex");
      expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
      expect(page.getByText(/Saving the rule sends/).elements()).toHaveLength(0);
    });

    it("keeps no channel while the page saves", async () => {
      const channels = $state<ChannelDef[]>([
        webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }),
      ]);
      render(ChannelsSection, { channels, onKeep: vi.fn(), busy: true });

      await expect.element(page.getByRole("button", KEEP)).toBeDisabled();
    });

    it("does not offer to keep a channel to someone who cannot edit the rule", async () => {
      pageState.data = {
        effectivePermissions: ["alerts.read"],
      } as unknown as typeof pageState.data;
      await showing(webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }));

      await expect.element(page.getByTestId("channel-state")).toBeVisible();
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("does not offer to keep a channel on a rule that is not stored", async () => {
      await showing(webhook({ state: AlertChannelState.Stopped, stopsAt: STOP }), {});

      await expect.element(page.getByTestId("channel-state")).toBeVisible();
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });

    it("offers to keep a stopped WhatsApp number that was typed in", async () => {
      const channels = $state<ChannelDef[]>([
        webhook({
          channelType: ChannelType.WhatsAppDm,
          destination: "+15551234567",
          state: AlertChannelState.Stopped,
          stopsAt: STOP,
        }),
      ]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Warning,
        ruleId: "rule-1",
      });

      await expect.element(page.getByRole("button", KEEP)).toBeVisible();
    });

    it("does not offer to keep a channel that goes to a member", async () => {
      const departed = "0199a1b2-0000-7000-8000-00000000000c";
      const channels = $state<ChannelDef[]>([
        inApp({
          id: "channel-2",
          destination: departed,
          storedDestination: departed,
          recipient: { subjectId: departed, canReceive: false },
          state: AlertChannelState.Stopped,
          stopsAt: STOP,
        }),
      ]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Warning,
        ruleId: "rule-1",
      });

      await expect.element(page.getByTestId("channel-state")).toBeVisible();
      expect(page.getByRole("button", KEEP).elements()).toHaveLength(0);
    });
  });

  describe("a rule that goes only to a TV", () => {
    const device = (kind: string): ChannelDef => ({
      _uid: kind,
      channelType: ChannelType.DeviceAction,
      destination: kind,
      destinationLabel: "",
      metadata: { capabilities: ["notify"] },
    });

    it.each([
      { kinds: ["tv"], warns: true },
      { kinds: ["tv", "companion"], warns: false },
      { kinds: ["companion"], warns: false },
      { kinds: [], warns: false },
    ])("warns for $kinds: $warns", async ({ kinds, warns }) => {
      catalogCurrent = { ...catalog, alertScreenKinds: ["tv"] };
      const channels = $state<ChannelDef[]>(kinds.map(device));
      await render(ChannelsSection, { channels });

      await expect.element(page.getByRole("button", { name: "Add channel" })).toBeVisible();
      expect(page.getByTestId("screens-only-warning").elements()).toHaveLength(warns ? 1 : 0);
    });
  });

  describe("channels on Nocturne Relay", () => {
    function relayedStatuses(): ChannelStatusResponse {
      const statuses = loadedStatuses();
      for (const c of statuses.channels ?? [])
        if (c.channelType === ChannelType.DiscordChannel) c.viaRelay = true;
      return statuses;
    }

    const discord = (): ChannelDef => ({
      _uid: "discord",
      channelType: ChannelType.DiscordChannel,
      destination: "1234567890123456789",
      destinationLabel: "",
    });

    const webhook = (): ChannelDef => ({
      _uid: "webhook",
      channelType: ChannelType.Webhook,
      destination: "https://example.test/hook",
      destinationLabel: "",
    });

    beforeEach(() => {
      statusCurrent = relayedStatuses();
    });

    it("labels a channel that goes through the relay", async () => {
      const channels = $state<ChannelDef[]>([discord(), webhook()]);
      await render(ChannelsSection, { channels, severity: AlertRuleSeverity.Warning });

      await expect
        .element(page.getByTestId("channel-via-relay"))
        .toMatchTextContent("Via Nocturne Relay");
      expect(page.getByTestId("channel-via-relay").elements()).toHaveLength(1);
    });

    it("asks nothing of the server while no channel kind goes through the relay", async () => {
      statusCurrent = loadedStatuses();
      const channels = $state<ChannelDef[]>([discord()]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        condition: defaultPayload("threshold"),
      });

      await expect.element(page.getByText("Discord channel", { exact: true })).toBeVisible();
      await new Promise((r) => setTimeout(r, 600));
      expect(classifyRelayChannelRequirement).not.toHaveBeenCalled();
    });

    it("holds back relay channels on an urgent low rule until it has another channel", async () => {
      classifyRelayChannelRequirement.mockResolvedValue({ requirement: "non_relay_first" });
      const channels = $state<ChannelDef[]>([]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        condition: defaultPayload("threshold"),
      });

      await expect.element(page.getByTestId("relay-non-relay-first")).toBeVisible();
      expect(classifyRelayChannelRequirement).toHaveBeenCalledWith(
        expect.objectContaining({
          severity: AlertRuleSeverity.Critical,
          conditionType: "threshold",
        })
      );
      await page.getByRole("button", { name: "Add channel" }).click();
      await expect
        .element(page.getByRole("menuitem", { name: /Post to a Discord channel/i }))
        .toHaveAttribute("aria-disabled", "true");
      await expect
        .element(page.getByRole("menuitem", { name: /POST to a custom URL/i }))
        .not.toHaveAttribute("aria-disabled", "true");
    });

    it("lets an urgent low rule add a relay channel once it has another channel", async () => {
      classifyRelayChannelRequirement.mockResolvedValue({ requirement: "non_relay_first" });
      const channels = $state<ChannelDef[]>([webhook()]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        condition: defaultPayload("threshold"),
      });

      await expect.poll(() => classifyRelayChannelRequirement.mock.calls.length).toBe(1);
      expect(page.getByTestId("relay-non-relay-first").elements()).toHaveLength(0);
      await page.getByRole("button", { name: "Add channel" }).click();
      await expect
        .element(page.getByRole("menuitem", { name: /Post to a Discord channel/i }))
        .not.toHaveAttribute("aria-disabled", "true");
    });

    it("holds back relay channels while the server cannot say what the rule needs", async () => {
      classifyRelayChannelRequirement.mockRejectedValue(new Error("offline"));
      const channels = $state<ChannelDef[]>([]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        condition: defaultPayload("threshold"),
      });

      await expect.poll(() => classifyRelayChannelRequirement.mock.calls.length).toBe(1);
      await expect.element(page.getByTestId("relay-non-relay-first")).toBeVisible();
      await page.getByRole("button", { name: "Add channel" }).click();
      await expect
        .element(page.getByRole("menuitem", { name: /Post to a Discord channel/i }))
        .toHaveAttribute("aria-disabled", "true");
    });

    it("goes back to the strictest need when the rule changes and the server cannot say more", async () => {
      classifyRelayChannelRequirement
        .mockResolvedValueOnce({ requirement: "none" })
        .mockRejectedValueOnce(new Error("offline"));
      const line = page.getByTestId("relay-non-relay-first");
      const { rerender } = await render(ChannelsSection, {
        channels: [discord()],
        severity: AlertRuleSeverity.Info,
        condition: defaultPayload("threshold"),
      });
      await expect.poll(() => classifyRelayChannelRequirement.mock.calls.length).toBe(1);
      await expect.element(line).not.toBeInTheDocument();

      await rerender({ severity: AlertRuleSeverity.Critical });

      await expect.element(line).toBeVisible();
      await expect.poll(() => classifyRelayChannelRequirement.mock.calls.length).toBe(2);
      await expect.element(line).toBeVisible();
    });

    it("uses the requirement it is given without asking the server", async () => {
      const channels = $state<ChannelDef[]>([]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        requirement: RelayChannelRequirement.NonRelayFirst,
      });

      await expect.element(page.getByTestId("relay-non-relay-first")).toBeVisible();
      await new Promise((r) => setTimeout(r, 600));
      expect(classifyRelayChannelRequirement).not.toHaveBeenCalled();
    });

    it("tells a reader who cannot change the rule nothing the server did not say", async () => {
      pageState.data = {
        effectivePermissions: ["alerts.read"],
      } as unknown as typeof pageState.data;
      const channels = $state<ChannelDef[]>([discord()]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Critical,
        condition: defaultPayload("threshold"),
      });

      await expect.element(page.getByTestId("channel-via-relay")).toBeVisible();
      await new Promise((r) => setTimeout(r, 600));
      expect(classifyRelayChannelRequirement).not.toHaveBeenCalled();
      expect(page.getByTestId("relay-non-relay-first").elements()).toHaveLength(0);
    });

    it("says to add a channel off the relay only to a reader who can change the rule", async () => {
      const line = () => page.getByTestId("relay-non-relay-first");
      const props = {
        severity: AlertRuleSeverity.Critical,
        requirement: RelayChannelRequirement.NonRelayFirst,
      };
      const { unmount } = await render(ChannelsSection, { channels: [discord()], ...props });
      await expect
        .element(line())
        .toMatchTextContent("Add a channel that does not use Nocturne Relay first.");
      unmount();

      pageState.data = {
        effectivePermissions: ["alerts.read"],
      } as unknown as typeof pageState.data;
      await render(ChannelsSection, { channels: [discord()], ...props });
      await expect
        .element(line())
        .toMatchTextContent(
          "An urgent low alert needs a channel that does not use Nocturne Relay."
        );
      await expect.element(line()).not.toMatchTextContent("Add a channel");
    });

    const levelOne = { steps: [{ after: 1, level: 1 }] };

    const tv = (): ChannelDef => ({
      _uid: "tv",
      channelType: ChannelType.DeviceAction,
      destination: "tv",
      destinationLabel: "",
    });

    it("does not count a TV as a channel off the relay when it warns that all use it", async () => {
      catalogCurrent = { ...catalog, alertScreenKinds: ["tv"] };
      await render(ChannelsSection, {
        channels: [discord(), tv()],
        severity: AlertRuleSeverity.Warning,
        requirement: RelayChannelRequirement.Warn,
      });

      await expect.element(page.getByTestId("relay-only-warning")).toBeVisible();
    });

    it.each([0, 1])(
      "warns when only a TV is beside a relay channel at level %i",
      async (fromLevel) => {
        catalogCurrent = { ...catalog, alertScreenKinds: ["tv"] };
        await render(ChannelsSection, {
          channels: [tv(), { ...discord(), fromLevel }],
          severity: AlertRuleSeverity.Critical,
          requirement: RelayChannelRequirement.NonRelayFirst,
          renotify: levelOne,
        });

        await expect
          .element(page.getByTestId("relay-non-relay-first"))
          .toMatchTextContent("Add a channel that does not use Nocturne Relay first.");
      }
    );

    it("holds back a relay channel that would have only a TV beside it", async () => {
      catalogCurrent = { ...catalog, alertScreenKinds: ["tv"] };
      await render(ChannelsSection, {
        channels: [tv()],
        severity: AlertRuleSeverity.Critical,
        requirement: RelayChannelRequirement.NonRelayFirst,
      });

      await page.getByRole("button", { name: "Add channel" }).click();
      await expect
        .element(page.getByRole("menuitem", { name: /Post to a Discord channel/i }))
        .toHaveAttribute("aria-disabled", "true");
    });

    it.each([
      {
        is: "a relay channel starts below the only channel off the relay",
        channels: () => [discord(), { ...webhook(), fromLevel: 1 }],
        renotify: levelOne,
        warns: true,
      },
      {
        is: "a channel off the relay starts beside the relay channel",
        channels: () => [discord(), webhook()],
        renotify: levelOne,
        warns: false,
      },
      {
        is: "only the relay channel starts at a later level",
        channels: () => [{ ...discord(), fromLevel: 1 }, webhook()],
        renotify: levelOne,
        warns: false,
      },
      {
        is: "no step reaches the level of the channel off the relay",
        channels: () => [discord(), { ...webhook(), fromLevel: 1 }],
        renotify: null,
        warns: false,
      },
    ])("warns of a save the server refuses: $is", async ({ channels, renotify, warns }) => {
      await render(ChannelsSection, {
        channels: channels(),
        severity: AlertRuleSeverity.Critical,
        requirement: RelayChannelRequirement.NonRelayFirst,
        renotify,
      });

      await expect.element(page.getByTestId("channel-via-relay")).toBeVisible();
      const warning = page.getByTestId("relay-non-relay-first");
      expect(warning.elements()).toHaveLength(warns ? 1 : 0);
      if (warns)
        await expect
          .element(warning)
          .toMatchTextContent(
            "Under Repeat, set a channel that does not use Nocturne Relay to level 0, or add one here."
          );
    });

    it("holds back a relay channel that would start below the only channel off the relay", async () => {
      await render(ChannelsSection, {
        channels: [{ ...webhook(), fromLevel: 1 }],
        severity: AlertRuleSeverity.Critical,
        requirement: RelayChannelRequirement.NonRelayFirst,
        renotify: levelOne,
      });

      await page.getByRole("button", { name: "Add channel" }).click();
      const discordItem = page.getByRole("menuitem", { name: /Post to a Discord channel/i });
      await expect.element(discordItem).toHaveAttribute("aria-disabled", "true");
      await expect.element(discordItem).toMatchTextContent("to level 0 first.");
    });

    it("warns a low rule whose every channel goes through the relay", async () => {
      classifyRelayChannelRequirement.mockResolvedValue({ requirement: "warn" });
      const channels = $state<ChannelDef[]>([discord()]);
      await render(ChannelsSection, {
        channels,
        severity: AlertRuleSeverity.Warning,
        condition: defaultPayload("threshold"),
      });

      await expect.element(page.getByTestId("relay-only-warning")).toBeVisible();
    });
  });
});
