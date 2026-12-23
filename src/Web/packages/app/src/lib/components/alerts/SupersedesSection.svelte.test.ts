import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { ChannelType, type AlertRuleResponse } from "@nocturne/api-client";
import SupersedesSection from "./SupersedesSection.svelte";
import type { ChannelDef } from "./types";

const low: AlertRuleResponse = {
  id: "low",
  name: "Low",
  channels: [
    { channelType: ChannelType.InApp, destination: "member" },
    { channelType: ChannelType.TelegramDm, destination: "chat" },
  ],
};
const high: AlertRuleResponse = { id: "high", name: "High", channels: [] };

const inApp: ChannelDef = { channelType: ChannelType.InApp, destination: "member" } as ChannelDef;

describe("SupersedesSection", () => {
  it("lists the other alerts and checks the ones this alert replaces", async () => {
    await render(SupersedesSection, { supersedes: ["low"], rules: [low, high], channels: [inApp] });

    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeChecked();
    await expect.element(page.getByRole("checkbox", { name: "High" })).not.toBeChecked();
  });

  it("warns when a replaced alert uses a channel this alert does not", async () => {
    await render(SupersedesSection, { supersedes: ["low"], rules: [low, high], channels: [inApp] });

    await expect
      .element(page.getByTestId("alert-supersedes-channels"))
      .toMatchTextContent("Telegram DM");
  });

  it("gives no warning when this alert uses every channel of the alerts it replaces", async () => {
    await render(SupersedesSection, {
      supersedes: ["low"],
      rules: [low],
      channels: [inApp, { channelType: ChannelType.TelegramDm, destination: "chat" } as ChannelDef],
    });

    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeChecked();
    expect(page.getByTestId("alert-supersedes-channels").elements()).toHaveLength(0);
  });

  it("disables an alert this alert cannot replace and says why", async () => {
    await render(SupersedesSection, {
      supersedes: [],
      rules: [low, high],
      channels: [inApp],
      blocked: ["high"],
    });

    await expect.element(page.getByRole("checkbox", { name: "High" })).toBeDisabled();
    await expect
      .element(page.getByRole("checkbox", { name: "High" }))
      .toHaveAccessibleDescription(
        "This alert already replaces the alert you are editing, directly or through other alerts."
      );
    await expect.element(page.getByRole("checkbox", { name: "Low" })).toBeEnabled();
  });

  it("adds an alert when it is checked", async () => {
    await render(SupersedesSection, { supersedes: [], rules: [low, high], channels: [inApp] });

    await page.getByRole("checkbox", { name: "High" }).click();

    await expect.element(page.getByRole("checkbox", { name: "High" })).toBeChecked();
  });
});
