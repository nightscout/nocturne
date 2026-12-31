import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { AlertRuleChannelResponse, AlertSetupStatus, AlertSetupTest } from "#lib/api/index.js";

const api = vi.hoisted(() => ({
  save: vi.fn(),
  keep: vi.fn(),
  send: vi.fn(),
  confirm: vi.fn(),
  test: undefined as unknown,
  /** What the setup is once a test was sent; the page keeps what it had without it. */
  setup: undefined as unknown,
  listen: vi.fn(),
  requestPermission: vi.fn(),
}));

vi.mock("#lib/api/generated/setupAlerts.generated.remote.js", () => ({
  saveAlertSetup: remoteCommand((arg) => api.save(arg)),
  keepSetupChannel: remoteCommand((arg) => api.keep(arg)),
  sendSetupTestAlert: remoteCommand(() => api.send()),
  confirmSetupTestAlertReceived: remoteCommand((arg) => api.confirm(arg)),
  setUrgentLowRecipient: remoteCommand(() => undefined),
  getAlertSetup: () => remoteQuery(() => api.setup),
  getSetupTestAlert: () => remoteQuery(() => api.test),
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => ({ items: [] })),
}));
vi.mock("#lib/api/generated/linkedPlatforms.generated.remote.js", () => ({
  getLinkedPlatforms: () => remoteQuery(() => ({ platforms: [] })),
}));
vi.mock("#lib/api/generated/systems.generated.remote.js", () => ({
  getChannelStatuses: () =>
    remoteQuery(() => ({
      channels: [
        { channelType: "telegram_dm", offered: true, requiresDestination: false },
        { channelType: "resend_email", offered: true, requiresDestination: true },
      ],
    })),
}));
vi.mock("#lib/api/generated/clientDevices.generated.remote.js", () => ({
  getCapabilityCatalog: () => remoteQuery(() => ({ kinds: [], capabilities: [] })),
}));
vi.mock("#lib/audio/alarm-sounds.js", () => ({
  getNotificationPermission: () => "default",
  requestNotificationPermission: api.requestPermission,
}));
vi.mock("#lib/stores/alert-notifications.svelte.js", () => ({
  listenForAlertNotifications: api.listen,
}));

import {
  AlertsProblemCause,
  AlertChannelState,
  AlertRouting,
  AlertThresholdSource,
  ChannelType,
  StarterAlertKind,
} from "#lib/api/index.js";
import { page as pageState } from "$app/state";
import { formatMediumDate } from "#lib/utils/formatting.js";
import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
import { writePlan } from "#lib/setup-plan/plan-storage.js";
import AlertSetup from "./AlertSetup.svelte";

function status(overrides: Partial<AlertSetupStatus> = {}): AlertSetupStatus {
  return {
    routing: AlertRouting.ToYou,
    glucoseUnits: "mg/dl",
    saved: false,
    rules: [
      { kind: StarterAlertKind.UrgentLow, isEnabled: true, threshold: 55 },
      { kind: StarterAlertKind.Low, isEnabled: true, threshold: 70 },
      { kind: StarterAlertKind.High, isEnabled: true, threshold: 250 },
      { kind: StarterAlertKind.NoReadings, isEnabled: true },
    ],
    toThisDevice: true,
    channels: [],
    channelTypesOffered: [ChannelType.TelegramDm, ChannelType.ResendEmail],
    deliversWhileClosed: false,
    needsDeliveryWhileClosed: false,
    verified: false,
    members: [],
    thresholdsFrom: AlertThresholdSource.Defaults,
    ...overrides,
  };
}

const sentTest: AlertSetupTest = {
  instanceId: "0199aaaa-0000-7000-8000-000000000001",
  ruleName: "Urgent low",
  deliveries: [
    { id: "delivery-1", channelType: ChannelType.InApp, status: "delivered", destination: "owner" },
  ],
};

const self = { kind: "self" } as const;
const urgentLowSwitch = () => page.getByRole("switch", { name: "Urgent low" });
const note = () => page.getByText("You will not be alerted to urgent lows");

describe("alerts guided page", () => {
  beforeEach(() => {
    api.save.mockReset().mockImplementation(() => status({ saved: true }));
    api.keep.mockReset();
    api.send.mockReset().mockResolvedValue(sentTest);
    pageState.data = {} as unknown as typeof pageState.data;
    api.confirm.mockReset().mockImplementation(() => status({ saved: true, verified: true }));
    api.listen.mockReset().mockReturnValue(() => {});
    api.requestPermission.mockReset().mockResolvedValue("granted");
    api.test = sentTest;
    api.setup = undefined;
  });

  it("offers the four starter rules at the common starting points, in the owner's units", async () => {
    await render(AlertSetup, {
      status: status({
        glucoseUnits: "mmol",
        rules: [
          { kind: StarterAlertKind.UrgentLow, isEnabled: true, threshold: 3.1 },
          { kind: StarterAlertKind.Low, isEnabled: true, threshold: 3.9 },
          { kind: StarterAlertKind.High, isEnabled: true, threshold: 13.9 },
          { kind: StarterAlertKind.NoReadings, isEnabled: true },
        ],
      }),
      voice: self,
    });

    await expect
      .element(
        page.getByText(
          "These are common starting points. Set them to what you and your care team agreed."
        )
      )
      .toBeVisible();
    expect(document.body.textContent).not.toContain("thresholds from your Nightscout site");
    await expect
      .element(page.getByRole("spinbutton", { name: "Urgent low threshold" }))
      .toHaveValue(3.1);
    await expect
      .element(page.getByRole("spinbutton", { name: "High threshold" }))
      .toHaveValue(13.9);
    await expect
      .element(page.getByRole("switch", { name: "No readings for 20 minutes" }))
      .toBeChecked();
  });

  it.each([
    { units: "mg/dl", unitLabel: "mg/dL" },
    { units: "mmol", unitLabel: "mmol/L" },
  ])("says which side of each level alerts, in $unitLabel", async ({ units, unitLabel }) => {
    await render(AlertSetup, { status: status({ glucoseUnits: units }), voice: self });

    for (const [kind, side] of [
      [StarterAlertKind.UrgentLow, "Below"],
      [StarterAlertKind.Low, "Below"],
      [StarterAlertKind.High, "Above"],
    ]) {
      const row = page.getByTestId(`starter-rule-${kind}`);
      await expect.element(row.getByText(side)).toBeVisible();
      await expect.element(row.getByText(unitLabel)).toBeVisible();
    }
  });

  it("says the thresholds came from Nightscout when they did, and shows them", async () => {
    await render(AlertSetup, {
      status: status({
        thresholdsFrom: AlertThresholdSource.Nightscout,
        rules: [
          { kind: StarterAlertKind.UrgentLow, isEnabled: true, threshold: 54 },
          { kind: StarterAlertKind.Low, isEnabled: true, threshold: 80 },
          { kind: StarterAlertKind.High, isEnabled: false, threshold: 200 },
          { kind: StarterAlertKind.NoReadings, isEnabled: true },
        ],
      }),
      voice: self,
    });

    await expect
      .element(
        page.getByText(
          "These are the thresholds from your Nightscout site. Check that they are still right."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("These are common starting points."))
      .not.toBeInTheDocument();
    await expect
      .element(page.getByRole("spinbutton", { name: "Low threshold", exact: true }))
      .toHaveValue(80);
    await expect.element(page.getByRole("switch", { name: "High", exact: true })).not.toBeChecked();
  });

  it("shows a rule set in the rule editor with no level, and sends no level for it", async () => {
    await render(AlertSetup, {
      status: status({
        saved: true,
        rules: [
          { kind: StarterAlertKind.UrgentLow, isEnabled: true, threshold: 55 },
          { kind: StarterAlertKind.Low, isEnabled: true, setInRuleEditor: true },
          { kind: StarterAlertKind.High, isEnabled: true, threshold: 250 },
          { kind: StarterAlertKind.NoReadings, isEnabled: true },
        ],
      }),
      voice: self,
    });

    await expect
      .element(page.getByTestId("starter-rule-Low-from-editor"))
      .toMatchTextContent("Set in the rule editor");
    await expect
      .element(page.getByRole("spinbutton", { name: "Low threshold", exact: true }))
      .not.toBeInTheDocument();

    await page.getByRole("button", { name: "Save changes" }).click();

    expect(api.save).toHaveBeenCalled();
    const sent = api.save.mock.calls[0][0].rules.find(
      (r: { kind: string }) => r.kind === StarterAlertKind.Low
    );
    expect(sent).toEqual({ kind: StarterAlertKind.Low, isEnabled: true, threshold: undefined });
  });

  it("notes, without blocking, that urgent lows go unalerted once urgent low is off", async () => {
    await render(AlertSetup, { status: status(), voice: self });
    await expect.element(note()).not.toBeInTheDocument();

    await urgentLowSwitch().click();
    await expect.element(note()).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Send a test alert" })).toBeEnabled();

    await urgentLowSwitch().click();
    await expect.element(note()).not.toBeInTheDocument();
  });

  it("saves, sends a test to this device, and is done only when the owner says it arrived", async () => {
    await render(AlertSetup, { status: status(), voice: self });

    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect.element(page.getByText("Did it arrive?")).toBeVisible();
    expect(api.listen).toHaveBeenCalledOnce();
    expect(api.requestPermission).toHaveBeenCalled();
    expect(api.save).toHaveBeenCalledWith(expect.objectContaining({ channels: undefined }));
    expect(api.save.mock.calls[0][0].rules).toHaveLength(4);
    await expect.element(page.getByTestId("alerts-verified")).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();

    await page.getByLabelText(/I understand these alerts only show while Nocturne is open/).click();
    await page.getByRole("button", { name: "Yes" }).click();

    expect(api.confirm).toHaveBeenCalledWith({
      instanceId: sentTest.instanceId,
      request: { acknowledgedOpenPageOnly: true, arrived: ["delivery-1"] },
    });
    await expect.element(page.getByTestId("alerts-verified")).toBeVisible();
  });

  it("troubleshoots a test that did not arrive: permission, Do Not Disturb and what Nocturne sent", async () => {
    const providerText = "No destination";
    const failed = Object.assign(
      { channelType: ChannelType.InApp, status: "failed" },
      { lastError: providerText }
    );
    api.requestPermission.mockResolvedValue("denied");
    api.send.mockResolvedValue({ ...sentTest, deliveries: [failed] });
    api.test = { ...sentTest, deliveries: [failed] };
    await render(AlertSetup, { status: status(), voice: self });

    await page.getByRole("button", { name: "Send a test alert" }).click();
    await page.getByRole("button", { name: "No", exact: true }).click();

    await expect.element(page.getByTestId("troubleshoot-permission")).toMatchTextContent(/blocked/);
    await expect.element(page.getByText(/Do Not Disturb/)).toBeVisible();
    const delivery = page.getByTestId("troubleshoot-delivery");
    await expect.element(delivery).toMatchTextContent(/Nocturne could not send it\./);
    await expect.element(delivery).not.toMatchTextContent(providerText);
    expect(api.confirm).not.toHaveBeenCalled();
    await expect.element(page.getByRole("button", { name: "Send another test" })).toBeVisible();
  });

  it("warns that this device cannot wake anyone, and puts other channels behind Send somewhere else", async () => {
    await render(AlertSetup, { status: status(), voice: self });
    await expect.element(page.getByTestId("this-device")).toBeVisible();
    await expect
      .element(page.getByTestId("this-device-limit"))
      .toMatchTextContent(/Nocturne cannot wake you with this/);

    await page.getByRole("button", { name: "Send somewhere else" }).click();

    await expect.element(page.getByRole("button", { name: "Add channel" })).toBeVisible();
    await expect.element(page.getByTestId("this-device")).not.toBeInTheDocument();
  });

  it("steers a caregiver to a destination that works while Nocturne is closed before it can be done", async () => {
    api.save.mockImplementation(() =>
      status({
        saved: true,
        routing: AlertRouting.ToYouAsCaregiver,
        needsDeliveryWhileClosed: true,
      })
    );
    await render(AlertSetup, {
      status: status({
        routing: AlertRouting.ToYouAsCaregiver,
        toThisDevice: false,
        needsDeliveryWhileClosed: true,
      }),
      voice: { kind: "named", name: "Sam" },
    });

    await expect.element(page.getByRole("button", { name: "Add channel" })).toBeVisible();
    await expect
      .element(page.getByTestId("alerts-caregiver-note"))
      .toMatchTextContent("Alerts about Sam's glucose come to you.");
    await expect
      .element(page.getByTestId("alerts-starting-points"))
      .toMatchTextContent("Set them to what you and Sam's care team agreed.");

    await page.getByRole("button", { name: "Send to this device instead" }).click();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect.element(page.getByTestId("alerts-needs-closed-channel")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();
  });

  it("says overnight only once a caregiver's alerts go somewhere that works while Nocturne is closed", async () => {
    await render(AlertSetup, {
      status: status({
        saved: true,
        routing: AlertRouting.ToYouAsCaregiver,
        toThisDevice: false,
        needsDeliveryWhileClosed: true,
        deliversWhileClosed: true,
      }),
      voice: { kind: "named", name: "Sam" },
    });

    await expect
      .element(page.getByTestId("alerts-caregiver-note"))
      .toMatchTextContent("Alerts about Sam's glucose come to you, including overnight.");
  });

  it("lets a caregiver whose channel works while Nocturne is closed finish", async () => {
    const working = status({
      saved: true,
      routing: AlertRouting.ToYouAsCaregiver,
      toThisDevice: false,
      needsDeliveryWhileClosed: true,
      deliversWhileClosed: true,
    });
    api.save.mockResolvedValue(working);
    api.confirm.mockResolvedValue({ ...working, verified: true });
    await render(AlertSetup, { status: working, voice: { kind: "named", name: "Sam" } });

    await page.getByRole("button", { name: "Send a test alert" }).click();
    await expect.element(page.getByText("Did it arrive?")).toBeVisible();
    await expect.element(page.getByTestId("alerts-needs-closed-channel")).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Yes" }).click();

    await expect.element(page.getByTestId("alerts-verified")).toBeVisible();
  });

  it("leaves a helper's alerts to the person they hand over to", async () => {
    await render(AlertSetup, {
      status: status({ routing: AlertRouting.LeftForRecipient }),
      voice: self,
    });

    await expect
      .element(page.getByText("The person you hand this over to will choose where alerts go"))
      .toBeVisible();
    await expect.element(urgentLowSwitch()).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Send a test alert" }))
      .not.toBeInTheDocument();
  });

  it("offers a patient to alert someone else to urgent lows once the rules are saved", async () => {
    await render(AlertSetup, { status: status({ saved: true }), voice: self });

    await expect.element(page.getByTestId("alerts-someone-else")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "Go to Sharing" })).toBeVisible();
  });

  it("tells a patient what a member added to urgent lows sees, and that it needs Nocturne open", async () => {
    await render(AlertSetup, {
      status: status({
        saved: true,
        members: [{ subjectId: "m1", name: "Partner", alertedToUrgentLows: true }],
      }),
      voice: self,
    });

    await expect.element(page.getByRole("switch", { name: "Partner" })).toBeChecked();
    await expect
      .element(page.getByTestId("alerts-member-limit"))
      .toMatchTextContent(/including your glucose value.*only show while they have Nocturne open/);
  });

  describe("the state of a saved channel", () => {
    const STOPPED_ON = "2026-12-01T00:00:00Z";
    const channelState = () => page.getByTestId("channel-state");
    const keepButton = () => page.getByRole("button", { name: "Keep this channel" });

    const stopped = (over: Partial<AlertRuleChannelResponse> = {}): AlertRuleChannelResponse => ({
      id: "channel-1",
      channelType: ChannelType.DiscordChannel,
      destination: "1234567890123456789",
      state: AlertChannelState.Stopped,
      typedIn: true,
      stopsAt: STOPPED_ON,
      ...over,
    });

    /** A test whose only channel does not send. */
    const failedTest: AlertSetupTest = {
      ...sentTest,
      deliveries: [{ id: "delivery-1", channelType: ChannelType.DiscordChannel, status: "failed" }],
    };
    function failTest() {
      api.send.mockResolvedValue(failedTest);
      api.test = failedTest;
    }

    function savedTo(...channels: AlertRuleChannelResponse[]): AlertSetupStatus {
      return status({ saved: true, toThisDevice: false, channels });
    }

    beforeEach(() => {
      pageState.data = { effectivePermissions: ["*"] } as unknown as typeof pageState.data;
    });

    it.each([true, false])(
      "calls the alerts set up when the server does, also beside a stopped channel: %s",
      async (verified) => {
        render(AlertSetup, { status: { ...savedTo(stopped()), verified }, voice: self });

        await expect
          .element(channelState())
          .toHaveTextContent(`This channel stopped on ${formatMediumDate(STOPPED_ON)}.`);
        expect(page.getByTestId("alerts-verified").elements()).toHaveLength(verified ? 1 : 0);
      }
    );

    it("says that a direct message has no recipient, and not that the platform is not linked", async () => {
      render(AlertSetup, {
        status: savedTo({
          id: "channel-2",
          channelType: ChannelType.TelegramDm,
          destination: "864203571",
          state: AlertChannelState.NoRecipient,
        }),
        voice: self,
      });

      await expect.element(channelState()).toHaveTextContent("This channel has no recipient.");
      expect(page.getByText(/not linked/i).elements()).toHaveLength(0);
      expect(keepButton().elements()).toHaveLength(0);
    });

    it("says nothing about a channel whose state the API does not send", async () => {
      render(AlertSetup, {
        status: {
          ...savedTo(stopped({ state: null as unknown as undefined, stopsAt: undefined })),
          verified: true,
        },
        voice: self,
      });

      await expect.element(page.getByTestId("alerts-verified")).toBeVisible();
      expect(channelState().elements()).toHaveLength(0);
    });

    it("keeps a stopped channel only when the owner asks for it", async () => {
      api.keep.mockResolvedValue(
        savedTo(stopped({ state: AlertChannelState.Active, stopsAt: undefined }))
      );
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await keepButton().click();

      await expect.element(channelState()).not.toBeInTheDocument();
      expect(api.keep).toHaveBeenCalledWith("channel-1");
      expect(api.save).not.toHaveBeenCalled();
    });

    it("sends a stopped channel back with a save, still stopped, and keeps it by its new id", async () => {
      api.save.mockResolvedValue(savedTo(stopped({ id: "channel-new" })));
      api.keep.mockResolvedValue(savedTo(stopped({ id: "channel-new" })));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await page.getByRole("button", { name: "Save changes" }).click();

      await vi.waitFor(() => expect(api.save).toHaveBeenCalledOnce());
      expect(api.save.mock.calls[0][0].channels).toEqual([
        expect.objectContaining({
          channelType: ChannelType.DiscordChannel,
          destination: "1234567890123456789",
        }),
      ]);
      await expect.element(page.getByRole("button", { name: "Save changes" })).toBeEnabled();
      await expect.element(channelState()).toBeVisible();
      expect(api.keep).not.toHaveBeenCalled();

      await keepButton().click();
      await vi.waitFor(() => expect(api.keep).toHaveBeenCalledWith("channel-new"));
    });

    it("forgets the channels once the alerts go to this device", async () => {
      api.save.mockResolvedValue(status({ saved: true }));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await page.getByRole("button", { name: "Send to this device instead" }).click();
      await page.getByRole("button", { name: "Save changes" }).click();
      await vi.waitFor(() => expect(api.save).toHaveBeenCalledOnce());
      await expect.element(page.getByRole("button", { name: "Save changes" })).toBeEnabled();
      await page.getByRole("button", { name: "Send somewhere else" }).click();

      await expect.element(page.getByText("No channels configured")).toBeVisible();
      expect(channelState().elements()).toHaveLength(0);
      expect(keepButton().elements()).toHaveLength(0);
    });

    it("shows this device when a save leaves the alerts only there", async () => {
      api.save.mockResolvedValue(status({ saved: true }));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await page.getByRole("button", { name: "Save changes" }).click();

      await expect.element(page.getByTestId("this-device")).toBeVisible();
    });

    it("lets no save start while a channel is being kept", async () => {
      let answer: (kept: AlertSetupStatus) => void = () => {};
      api.keep.mockReturnValue(new Promise((resolve) => (answer = resolve)));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });
      const save = page.getByRole("button", { name: "Save changes" });

      await keepButton().click();
      await expect.element(save).toBeDisabled();

      answer(savedTo(stopped({ state: AlertChannelState.Active, stopsAt: undefined })));
      await expect.element(save).toBeEnabled();
    });

    it("lets a save start again after a channel could not be kept, and says so", async () => {
      api.keep.mockRejectedValue(new Error("network down"));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await keepButton().click();

      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Save changes" })).toBeEnabled();
      await expect.element(channelState()).toBeVisible();
    });

    it("tells a caregiver to keep or replace a stopped channel, and asks for a new test then", async () => {
      const caregiver = {
        routing: AlertRouting.ToYouAsCaregiver,
        needsDeliveryWhileClosed: true,
      };
      const before = { ...savedTo(stopped()), ...caregiver };
      api.save.mockResolvedValue(before);
      failTest();
      api.keep.mockResolvedValue({
        ...savedTo(stopped({ state: AlertChannelState.Active, stopsAt: undefined })),
        ...caregiver,
        deliversWhileClosed: true,
      });
      render(AlertSetup, { status: before, voice: self });

      await page.getByRole("button", { name: "Send a test alert" }).click();

      const wayForward = page.getByTestId("alert-test-not-sent");
      await expect
        .element(wayForward)
        .toMatchTextContent(
          "Discord channel (1234567890123456789): This channel has stopped. Keep it or remove it."
        );
      expect(page.getByTestId("alerts-needs-closed-channel").elements()).toHaveLength(0);
      await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();

      await keepButton().click();

      await expect.element(page.getByRole("button", { name: "Send another test" })).toBeVisible();
      await expect.element(wayForward).not.toBeInTheDocument();
      expect(page.getByText("Did it arrive?").elements()).toHaveLength(0);
    });

    it("tells a caregiver whose channel waits for the relay to test again later, not that it is the wrong channel", async () => {
      const waiting = {
        ...savedTo(stopped({ state: AlertChannelState.RelayUnavailable, stopsAt: undefined })),
        routing: AlertRouting.ToYouAsCaregiver,
        needsDeliveryWhileClosed: true,
      };
      api.save.mockResolvedValue(waiting);
      failTest();
      render(AlertSetup, { status: waiting, voice: self });

      await page.getByRole("button", { name: "Send a test alert" }).click();

      await expect
        .element(page.getByTestId("alert-test-not-sent"))
        .toMatchTextContent(
          /Nocturne Relay does not send alerts now\. Wait until it does, or remove this channel\./
        );
      expect(page.getByTestId("alerts-needs-closed-channel").elements()).toHaveLength(0);
      await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();
    });

    describe("while the page follows a test", () => {
      const pending = {
        ...sentTest,
        deliveries: [
          {
            id: "delivery-1",
            channelType: ChannelType.DiscordChannel,
            status: "pending",
            deliversWhileClosed: true,
          },
        ],
      };
      const yes = () => page.getByRole("button", { name: "Yes" });
      const active = stopped({ state: AlertChannelState.Active, stopsAt: undefined });

      beforeEach(() => {
        api.send.mockResolvedValue(pending);
        api.test = pending;
      });

      it("keeps a stopped channel, and then asks for a new test instead of about the old one", async () => {
        api.keep.mockResolvedValue(savedTo(active));
        render(AlertSetup, { status: savedTo(stopped()), voice: self });
        await page.getByRole("button", { name: "Send a test alert" }).click();
        await expect.element(yes()).toBeEnabled();

        await keepButton().click();

        await vi.waitFor(() => expect(api.keep).toHaveBeenCalledOnce());
        await expect.element(page.getByRole("button", { name: "Send another test" })).toBeEnabled();
        expect(yes().elements()).toHaveLength(0);
        // Longer than one read of the test, which must not bring the question back.
        await new Promise((done) => setTimeout(done, 1700));
        expect(yes().elements()).toHaveLength(0);
      });

      it("still asks about the test after a save that leaves the channels as they were", async () => {
        api.save.mockResolvedValue(savedTo(active));
        render(AlertSetup, { status: savedTo(active), voice: self });
        await page.getByRole("button", { name: "Send a test alert" }).click();
        await expect.element(yes()).toBeEnabled();

        await urgentLowSwitch().click();
        await page.getByRole("button", { name: "Save changes" }).click();

        await vi.waitFor(() => expect(api.save).toHaveBeenCalledOnce());
        await expect.element(yes()).toBeEnabled();
      });

      it("takes the state each channel has when the test is sent, and keeps the edits", async () => {
        const relayDown = stopped({ state: AlertChannelState.RelayUnavailable, typedIn: false });
        api.setup = savedTo(active);
        api.save.mockResolvedValue(savedTo(relayDown));
        render(AlertSetup, { status: savedTo(relayDown), voice: self });
        await expect.element(channelState()).toBeVisible();
        await page.getByLabelText("Label (optional)").fill("Family");

        await page.getByRole("button", { name: "Send a test alert" }).click();

        await expect.element(yes()).toBeEnabled();
        await expect.element(channelState()).not.toBeInTheDocument();
        expect(page.getByTestId("alert-test-not-sent").elements()).toHaveLength(0);

        api.setup = savedTo(relayDown);
        await page.getByLabelText("Label (optional)").fill("Work");
        await page.getByRole("button", { name: "No", exact: true }).click();
        api.save.mockResolvedValue(savedTo({ ...active, destinationLabel: "Work" }));
        await page.getByRole("button", { name: "Send another test" }).click();

        // The relay stopped again: the reason shows, and another test needs no answer first.
        await expect.element(page.getByTestId("alert-test-not-sent")).toBeVisible();
        await expect.element(page.getByRole("button", { name: "Send another test" })).toBeEnabled();
        await expect.element(page.getByLabelText("Label (optional)")).toHaveValue("Work");
      });

      it("asks for a new test after a save that changes a channel", async () => {
        api.save.mockResolvedValue(savedTo({ ...active, destination: "987654321098765432" }));
        render(AlertSetup, { status: savedTo(active), voice: self });
        await page.getByRole("button", { name: "Send a test alert" }).click();
        await expect.element(yes()).toBeEnabled();

        await page.getByRole("button", { name: "Save changes" }).click();

        await expect.element(page.getByRole("button", { name: "Send another test" })).toBeEnabled();
        expect(yes().elements()).toHaveLength(0);
      });

      it("shows what became of the test after a read of it failed", async () => {
        let reads = 0;
        Object.defineProperty(api, "test", {
          configurable: true,
          get() {
            if (reads++ === 0) throw new Error("network down");
            return { ...pending, deliveries: [{ ...pending.deliveries[0], status: "failed" }] };
          },
        });
        try {
          render(AlertSetup, { status: savedTo(active), voice: self });
          await page.getByRole("button", { name: "Send a test alert" }).click();

          await expect
            .element(page.getByTestId("alerts-test-failed"), { timeout: 5000 })
            .toBeVisible();
          await expect.element(yes()).toBeDisabled();
          expect(page.getByRole("alert").elements()).toHaveLength(0);
        } finally {
          Object.defineProperty(api, "test", {
            configurable: true,
            writable: true,
            value: sentTest,
          });
        }
      });
    });

    it.each([
      [AlertChannelState.Stopped, "This channel has stopped. Keep it or remove it."],
      [AlertChannelState.NoRecipient, "This channel has no recipient. Replace it or remove it."],
      [
        AlertChannelState.RelayUnavailable,
        "Nocturne Relay does not send alerts now. Wait until it does, or remove this channel.",
      ],
    ])(
      "says what to do about the one channel that is %s, beside a Yes that is off",
      async (state, what) => {
        failTest();
        const channel = stopped({ state, destinationLabel: "Family" });
        render(AlertSetup, { status: savedTo(channel), voice: self });

        await page.getByRole("button", { name: "Send a test alert" }).click();

        await expect
          .element(page.getByTestId("alert-test-not-sent"))
          .toHaveTextContent(`Discord channel (Family): ${what}`);
        await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();
        await expect.element(page.getByTestId("alerts-test-failed")).toBeVisible();
      }
    );

    it("shows with a test that a channel removed and added again has stopped", async () => {
      failTest();
      const email = stopped({
        channelType: ChannelType.ResendEmail,
        destination: "one@example.invalid",
      });
      api.save.mockResolvedValue(savedTo({ ...email, id: "channel-new" }));
      render(AlertSetup, { status: savedTo(email), voice: self });
      await page.getByRole("button", { name: "Remove channel" }).click();
      await page.getByRole("button", { name: "Add channel" }).click();
      await page.getByRole("menuitem", { name: /Email/ }).click();
      await page.getByLabelText("Email address").fill("one@example.invalid");
      expect(channelState().elements()).toHaveLength(0);

      await page.getByRole("button", { name: "Send a test alert" }).click();

      await expect.element(channelState()).toBeVisible();
      await expect.element(keepButton()).toBeVisible();
      // The channels are the stored ones, so those of the other alerts stay.
      expect(api.save.mock.lastCall![0]).toMatchObject({ keepChannels: true });
    });

    it("saves nothing for a channel that was added and then not chosen", async () => {
      render(AlertSetup, { status: status({ saved: true }), voice: self });
      await page.getByRole("button", { name: "Send somewhere else" }).click();
      await page.getByRole("button", { name: "Add channel" }).click();
      await page.getByRole("menuitem", { name: /Email/ }).click();
      await page.getByRole("button", { name: "Send to this device instead" }).click();

      await page.getByRole("button", { name: "Send a test alert" }).click();

      await vi.waitFor(() => expect(api.send).toHaveBeenCalledOnce());
      expect(api.save).not.toHaveBeenCalled();
    });

    it("takes no input that the answer to a save would discard", async () => {
      let answer: (saved: AlertSetupStatus) => void = () => {};
      api.save.mockReturnValue(new Promise((resolve) => (answer = resolve)));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });
      const where = page.getByTestId("alerts-where");
      await expect.element(where).not.toHaveAttribute("inert");

      await page.getByRole("button", { name: "Save changes" }).click();
      await expect.element(where).toHaveAttribute("inert");

      answer(savedTo(stopped()));
      await expect.element(where).not.toHaveAttribute("inert");
    });

    it("does not ask to accept alerts on an open page only when the channel does not send", async () => {
      failTest();
      api.save.mockResolvedValue(savedTo(stopped()));
      render(AlertSetup, { status: savedTo(stopped()), voice: self });

      await page.getByRole("button", { name: "Send a test alert" }).click();

      await expect.element(page.getByText("Did it arrive?")).toBeVisible();
      expect(
        page.getByLabelText(/I understand these alerts only show while Nocturne is open/).elements()
      ).toHaveLength(0);
      await expect.element(page.getByRole("button", { name: "Yes" })).toBeDisabled();
    });
  });

  describe("a test that went to several channels", () => {
    const twoChannels: AlertSetupTest = {
      ...sentTest,
      deliveries: [
        {
          id: "d-here",
          channelType: ChannelType.InApp,
          status: "delivered",
          destination: "owner",
          deliversWhileClosed: false,
        },
        {
          id: "d-mail",
          channelType: ChannelType.ResendEmail,
          status: "delivered",
          destination: "one@example.invalid",
          deliversWhileClosed: true,
        },
        {
          id: "d-failed",
          channelType: ChannelType.ResendEmail,
          status: "failed",
          destination: "two@example.invalid",
          deliversWhileClosed: true,
        },
      ],
    };
    const mail = () => page.getByRole("checkbox", { name: /one@example\.invalid/ });
    const thisDevice = () => page.getByRole("checkbox", { name: /This device/ });
    const confirm = () => page.getByRole("button", { name: "Confirm" });

    beforeEach(() => {
      api.send.mockResolvedValue(twoChannels);
      api.test = twoChannels;
    });

    async function sendFrom(over: Partial<AlertSetupStatus>) {
      const saved = status({
        saved: true,
        toThisDevice: false,
        deliversWhileClosed: true,
        ...over,
      });
      api.save.mockResolvedValue(saved);
      render(AlertSetup, { status: saved, voice: self });
      await page.getByRole("button", { name: "Send a test alert" }).click();
      await expect.element(page.getByText("Where did it arrive?")).toBeVisible();
    }

    it("counts only the channels that the owner selects, and says which one failed", async () => {
      await sendFrom({});
      const failed = page.getByRole("checkbox", { name: /two@example\.invalid/ });
      await expect.element(failed).toBeDisabled();
      await expect.element(failed).toHaveAccessibleName(/Nocturne could not send it\./);
      await expect.element(confirm()).toBeDisabled();

      await mail().click();
      await confirm().click();

      expect(api.confirm).toHaveBeenCalledWith({
        instanceId: sentTest.instanceId,
        request: { acknowledgedOpenPageOnly: false, arrived: ["d-mail"] },
      });
      await expect.element(page.getByTestId("alerts-verified")).toBeVisible();
    });

    it("says what to do about a channel that does not send, and still takes an arrival elsewhere", async () => {
      await sendFrom({
        channels: [
          {
            id: "c1",
            channelType: ChannelType.ResendEmail,
            destination: "one@example.invalid",
            state: AlertChannelState.Active,
          },
          {
            id: "c2",
            channelType: ChannelType.ResendEmail,
            destination: "two@example.invalid",
            state: AlertChannelState.Stopped,
            typedIn: true,
          },
        ],
      });

      await expect
        .element(page.getByTestId("alert-test-not-sent"))
        .toHaveTextContent(
          "Email (two@example.invalid): This channel has stopped. Keep it or remove it."
        );
      await mail().click();
      await expect.element(confirm()).toBeEnabled();
    });

    it("saves only what was changed, so a test leaves the channels of each rule as they are", async () => {
      await sendFrom({});
      expect(api.save).not.toHaveBeenCalled();

      await page.getByRole("button", { name: "It did not arrive" }).click();
      await urgentLowSwitch().click();
      await page.getByRole("button", { name: "Send another test" }).click();
      await vi.waitFor(() => expect(api.save).toHaveBeenCalledOnce());
    });

    it("says why the setup is not complete when the test does not finish it", async () => {
      api.confirm.mockImplementation(() =>
        status({
          saved: true,
          verified: false,
          problem: { cause: AlertsProblemCause.NotTested, notSent: false, ruleName: "High" },
        })
      );
      await sendFrom({});
      await mail().click();
      await confirm().click();

      await expect
        .element(page.getByTestId("alerts-partly-verified"))
        .toMatchTextContent(/High: Send a test alert/);
      expect(page.getByTestId("alerts-verified").elements()).toHaveLength(0);
    });

    it("confirms the whole test when an older API names no deliveries", async () => {
      const unnamed = {
        ...sentTest,
        deliveries: [
          { channelType: ChannelType.TelegramDm, status: "delivered" },
          { channelType: ChannelType.ResendEmail, status: "delivered" },
        ],
      };
      api.send.mockResolvedValue(unnamed);
      api.test = unnamed;
      const saved = status({ saved: true, toThisDevice: false, deliversWhileClosed: true });
      render(AlertSetup, { status: saved, voice: self });
      await page.getByRole("button", { name: "Send a test alert" }).click();
      await page.getByRole("button", { name: "Yes" }).click();

      expect(api.confirm).toHaveBeenCalledWith({
        instanceId: sentTest.instanceId,
        request: { acknowledgedOpenPageOnly: false, arrived: undefined },
      });
    });

    it("asks to accept alerts on an open page only when they arrived nowhere else", async () => {
      await sendFrom({});

      await thisDevice().click();
      const accept = page.getByLabelText(/I understand these alerts only show/);
      await expect.element(accept).toBeVisible();
      await expect.element(confirm()).toBeDisabled();

      await mail().click();
      await expect.element(accept).not.toBeInTheDocument();
      await expect.element(confirm()).toBeEnabled();
    });

    it("lets a caregiver confirm a channel of another alert than the first", async () => {
      await sendFrom({
        routing: AlertRouting.ToYouAsCaregiver,
        needsDeliveryWhileClosed: true,
        deliversWhileClosed: false,
      });
      expect(page.getByTestId("alerts-needs-closed-channel").elements()).toHaveLength(0);

      await mail().click();
      await expect.element(confirm()).toBeEnabled();
    });

    it("needs a caregiver's test to arrive where it works while Nocturne is closed", async () => {
      await sendFrom({
        routing: AlertRouting.ToYouAsCaregiver,
        needsDeliveryWhileClosed: true,
        channels: [
          {
            id: "c2",
            channelType: ChannelType.ResendEmail,
            destination: "two@example.invalid",
            state: AlertChannelState.Stopped,
            typedIn: true,
          },
        ],
      });

      await thisDevice().click();
      await expect.element(page.getByTestId("alerts-needs-closed-channel")).toBeVisible();
      await expect.element(confirm()).toBeDisabled();

      await mail().click();
      await expect.element(confirm()).toBeEnabled();
    });
  });

  describe("starter alerts with channels of their own", () => {
    const telegram: AlertRuleChannelResponse = {
      id: "channel-1",
      channelType: ChannelType.TelegramDm,
      destination: "864203571",
      state: AlertChannelState.Active,
    };
    const ruleId = "0199bbbb-0000-7000-8000-000000000003";

    function withRules(high: object): AlertSetupStatus {
      const saved = status({ saved: true, toThisDevice: false, channels: [telegram] });
      return {
        ...saved,
        rules: saved.rules!.map((r) => (r.kind === StarterAlertKind.High ? { ...r, ...high } : r)),
      };
    }
    const own = () => page.getByTestId("alerts-own-channels");
    const saveChanges = () => page.getByRole("button", { name: "Save changes" });
    const lastSave = () => api.save.mock.lastCall![0];

    beforeEach(() => {
      api.save.mockImplementation(() => withRules({ ruleId, hasOwnChannels: true }));
    });

    it("says which alerts they are, and keeps every channel in a save of a switch", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true }),
        voice: self,
      });
      await expect.element(own()).toMatchTextContent(/have their own channels.*: High/);

      await urgentLowSwitch().click();
      await saveChanges().click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(true));
    });

    it("says that they are replaced before a save with other channels does it", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true }),
        voice: self,
      });

      await page.getByRole("button", { name: "Send to this device instead" }).click();
      await expect.element(own()).toMatchTextContent(/lose their own channels.*: High/);
      await saveChanges().click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(false));
      expect(lastSave().channels).toBeUndefined();
      await expect.element(own()).toMatchTextContent(/have their own channels/);
    });

    it("gives every alert the channels shown when the owner asks for it", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true }),
        voice: self,
      });

      await page.getByRole("button", { name: "Use these channels for every alert" }).click();
      await expect.element(own()).toMatchTextContent(/lose their own channels/);
      await page.getByRole("button", { name: "Send a test alert" }).click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(false));
      expect(lastSave().channels).toHaveLength(1);
      await urgentLowSwitch().click();
      await saveChanges().click();
      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(true));
    });

    it("says what to add to an alert that goes only to another member", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true, onlyToMembers: true }),
        voice: self,
      });

      const note = page.getByTestId("alerts-only-to-members-High");
      await expect.element(note).toMatchTextContent(/High goes only to other members/);
      await expect
        .element(note.getByRole("link", { name: "High" }))
        .toHaveAttribute("href", expect.stringContaining(ruleId));
      await expect.element(own()).not.toBeInTheDocument();
    });

    it("says that an alert with no channel alerts nobody, and gives it the channels when asked", async () => {
      await render(AlertSetup, { status: withRules({ ruleId, hasNoChannel: true }), voice: self });
      const note = page.getByTestId("alerts-no-channel-High");
      await expect.element(note).toMatchTextContent(/alerts nobody/);
      await expect.element(own()).not.toBeInTheDocument();

      await page.getByRole("button", { name: "Use these channels for every alert" }).click();
      await expect.element(note).toMatchTextContent(/it gets the channels shown here/);
      await saveChanges().click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(false));
    });

    it("lets the owner take back the same channels for every alert", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true }),
        voice: self,
      });

      await page.getByRole("button", { name: "Use these channels for every alert" }).click();
      await page
        .getByRole("button", { name: "Do not change the channels of the other alerts" })
        .click();
      await saveChanges().click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(true));
    });

    it("offers no way back while the channels shown are edited", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, hasOwnChannels: true }),
        voice: self,
      });
      const back = page.getByRole("button", {
        name: "Do not change the channels of the other alerts",
      });

      await page.getByRole("button", { name: "Use these channels for every alert" }).click();
      await expect.element(back).toBeVisible();
      await page.getByRole("button", { name: "Send to this device instead" }).click();

      await expect.element(back).not.toBeInTheDocument();
      await expect.element(own()).toMatchTextContent(/lose their own channels/);
    });

    it("says nothing when all alerts have the same channels or the alert is off", async () => {
      await render(AlertSetup, {
        status: withRules({ ruleId, isEnabled: false, onlyToMembers: true }),
        voice: self,
      });

      await expect.element(saveChanges()).toBeVisible();
      await expect.element(own()).not.toBeInTheDocument();
      expect(page.getByTestId("alerts-only-to-members-High").elements()).toHaveLength(0);
    });

    it("asks for channels in the first save", async () => {
      await render(AlertSetup, { status: status(), voice: self });

      await page.getByRole("button", { name: "Send a test alert" }).click();

      await vi.waitFor(() => expect(lastSave().keepChannels).toBe(false));
    });
  });
});

describe("the plan of a setup guide link", () => {
  afterEach(() => {
    writePlan(null);
    guidePlan.restore();
  });

  const form = () => [
    ...page
      .getByRole("switch")
      .elements()
      .map((e) => e.getAttribute("aria-checked")),
    ...page
      .getByRole("spinbutton")
      .elements()
      .map((e) => (e as HTMLInputElement).value),
    ...page
      .getByRole("checkbox")
      .elements()
      .map((e) => e.getAttribute("aria-checked")),
    ...page
      .getByRole("radio")
      .elements()
      .map((e) => e.getAttribute("aria-checked")),
  ];

  it("is named beside where alerts go, and changes no choice, level or save", async () => {
    const plain = await render(AlertSetup, { status: status(), voice: self });
    await expect.element(urgentLowSwitch()).toBeVisible();
    const before = form();
    expect(before.length).toBeGreaterThan(6);
    expect(page.getByTestId("alerts-planned").elements()).toHaveLength(0);
    await plain.unmount();

    writePlan({ ids: ["discord", "email", "sms", "dexcom"], acceptedBy: "subject-1" });
    pageState.data = {
      tenantSlug: "dev",
      user: { subjectId: "subject-1" },
    } as unknown as typeof pageState.data;
    guidePlan.restore();
    await render(AlertSetup, { status: status(), voice: self });

    await expect
      .element(page.getByTestId("alerts-planned"))
      .toMatchTextContent(/From your plan Discord and Email\. The plan adds no place\./);
    expect(form()).toEqual(before);
    expect(api.save).not.toHaveBeenCalled();
    expect(api.keep).not.toHaveBeenCalled();
  });
});
