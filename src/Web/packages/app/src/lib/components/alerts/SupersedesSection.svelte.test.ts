import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { AlertRuleSeverity, ChannelType, type AlertRuleResponse } from "@nocturne/api-client";
import SupersedesSection from "./SupersedesSection.svelte";
import { toChannelDef, type ChannelDef } from "./types";

const low: AlertRuleResponse = {
  id: "low",
  name: "Low",
  supersededBySeverities: [AlertRuleSeverity.Critical, AlertRuleSeverity.Warning],
  channels: [
    { channelType: ChannelType.InApp, destination: "member" },
    { channelType: ChannelType.TelegramDm, destination: "chat" },
  ],
};
const high: AlertRuleResponse = {
  id: "high",
  name: "High",
  supersededBySeverities: [AlertRuleSeverity.Critical, AlertRuleSeverity.Warning],
  channels: [],
};
const urgent: AlertRuleResponse = {
  id: "urgent",
  name: "Urgent low",
  supersededBySeverities: [AlertRuleSeverity.Critical],
  channels: [{ channelType: ChannelType.TelegramDm, destination: "chat" }],
};
const severity = AlertRuleSeverity.Warning;

const inApp: ChannelDef = { channelType: ChannelType.InApp, destination: "member" } as ChannelDef;

describe("SupersedesSection", () => {
  it("lists the other alerts and checks the ones this alert replaces", async () => {
    await render(SupersedesSection, {
      supersedes: ["low"],
      rules: [low, high],
      channels: [inApp],
      severity,
    });

    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeChecked();
    await expect.element(page.getByRole("checkbox", { name: "High" })).not.toBeChecked();
  });

  it("warns when a replaced alert uses a channel this alert does not", async () => {
    await render(SupersedesSection, {
      supersedes: ["low"],
      rules: [low, high],
      channels: [inApp],
      severity,
    });

    await expect
      .element(page.getByTestId("alert-supersedes-channels"))
      .toMatchTextContent("Telegram DM");
  });

  it("gives no warning when this alert uses every channel of the alerts it replaces", async () => {
    await render(SupersedesSection, {
      supersedes: ["low"],
      rules: [low],
      channels: [inApp, { channelType: ChannelType.TelegramDm, destination: "chat" } as ChannelDef],
      severity,
    });

    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeChecked();
    expect(page.getByTestId("alert-supersedes-channels").elements()).toHaveLength(0);
  });

  describe("for a reader who was not sent the destinations", () => {
    const webhook = (sameDestinationId: string) =>
      toChannelDef({ channelType: ChannelType.Webhook, sameDestinationId });
    const replaced: AlertRuleResponse = {
      ...low,
      channels: [{ channelType: ChannelType.Webhook, sameDestinationId: "place-a" }],
    };

    it("warns when the replaced alert uses another channel of the same type", async () => {
      await render(SupersedesSection, {
        supersedes: ["low"],
        rules: [replaced],
        channels: [webhook("place-b")],
        severity,
      });

      await expect
        .element(page.getByTestId("alert-supersedes-channels"))
        .toMatchTextContent("Webhook");
    });

    it("gives no warning when both alerts use the same channel", async () => {
      await render(SupersedesSection, {
        supersedes: ["low"],
        rules: [replaced],
        channels: [webhook("place-b"), webhook("place-a")],
        severity,
      });

      await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeChecked();
      expect(page.getByTestId("alert-supersedes-channels").elements()).toHaveLength(0);
    });
  });

  it("disables an alert this alert cannot replace and says why", async () => {
    await render(SupersedesSection, {
      supersedes: [],
      rules: [low, high],
      channels: [inApp],
      severity,
      blocked: ["high"],
    });

    await expect.element(page.getByRole("checkbox", { name: "High" })).toBeDisabled();
    await expect
      .element(page.getByRole("checkbox", { name: "High" }))
      .toHaveAccessibleDescription(
        "That alert already replaces this alert, directly or through other alerts."
      );
    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeEnabled();
  });

  it("disables a more severe alert, says why, and enables it when this alert is as severe", async () => {
    const view = await render(SupersedesSection, {
      supersedes: [],
      rules: [low, urgent],
      channels: [inApp],
      severity,
    });
    const checkbox = page.getByRole("checkbox", { name: "Urgent low" });

    await expect.element(checkbox).toBeDisabled();
    await expect
      .element(checkbox)
      .toHaveAccessibleDescription(
        "That alert is more severe than this alert. This alert cannot replace it."
      );
    await expect.element(page.getByRole("checkbox", { name: "Low", exact: true })).toBeEnabled();

    await view.rerender({ severity: AlertRuleSeverity.Critical });
    await expect.element(checkbox).toBeEnabled();
  });

  it("lets a person clear a more severe alert stored as replaced, with no channel warning", async () => {
    await render(SupersedesSection, {
      supersedes: ["urgent"],
      rules: [urgent],
      channels: [inApp],
      severity,
    });
    const checkbox = page.getByRole("checkbox", { name: "Urgent low" });

    await expect.element(checkbox).toBeChecked();
    expect(page.getByTestId("alert-supersedes-channels").elements()).toHaveLength(0);
    await checkbox.click();

    await expect.element(checkbox).not.toBeChecked();
  });

  it("adds an alert when it is checked", async () => {
    await render(SupersedesSection, {
      supersedes: [],
      rules: [low, high],
      channels: [inApp],
      severity,
    });

    await page.getByRole("checkbox", { name: "High" }).click();

    await expect.element(page.getByRole("checkbox", { name: "High" })).toBeChecked();
  });
});
