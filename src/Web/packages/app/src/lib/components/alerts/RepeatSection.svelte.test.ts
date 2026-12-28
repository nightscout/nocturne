import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import type { ComponentProps } from "svelte";
import { AlertChannelState, ChannelType, type AlertRenotify } from "@nocturne/api-client";
import RepeatSection from "./RepeatSection.svelte";
import {
  ALERT_SETTING_OPTIONS as limits,
  TIGHT_ALERT_SETTING_OPTIONS as tight,
} from "#lib/test-stubs/alert-setting-options.js";
import type { ChannelDef } from "./types";

const inApp: ChannelDef = { _uid: "a", channelType: ChannelType.InApp, destination: "" };
const webhook: ChannelDef = {
  _uid: "b",
  channelType: ChannelType.Webhook,
  destination: "https://example.test",
  destinationLabel: "Pager",
  fromLevel: 2,
};
const storedInApp: ChannelDef = { ...inApp, storedDestination: inApp.destination };
const storedWebhook: ChannelDef = { ...webhook, storedDestination: webhook.destination };

const withSteps: AlertRenotify = {
  intervalMinutes: 10,
  steps: [
    { after: 2, level: 1 },
    { after: 4, level: 2 },
  ],
};

type Props = ComponentProps<typeof RepeatSection>;

const show = (
  props: Omit<Props, "options" | "canEdit"> & {
    options?: Props["options"] | null;
    canEdit?: boolean;
  }
) =>
  render(RepeatSection, {
    ...props,
    canEdit: props.canEdit ?? true,
    options: props.options === null ? undefined : (props.options ?? limits),
  });

describe("RepeatSection", () => {
  it("shows only the switch while the alert is sent once", async () => {
    await show({ renotify: null, channels: [inApp] });

    await expect
      .element(
        page.getByRole("switch", { name: "Send the alert again until someone acknowledges it" })
      )
      .not.toBeChecked();
    expect(page.getByLabelText("Minutes between alerts").elements()).toHaveLength(0);
  });

  it("turns on with an interval and no steps, and hides the channel levels", async () => {
    await show({ renotify: null, channels: [inApp] });

    await page
      .getByRole("switch", { name: "Send the alert again until someone acknowledges it" })
      .click();

    await expect.element(page.getByLabelText("Minutes between alerts")).toHaveValue(15);
    expect(page.getByTestId("alert-repeat-channel-levels").elements()).toHaveLength(0);
  });

  it("shows each step and a level choice for each channel when the alert has steps", async () => {
    await show({ renotify: withSteps, channels: [inApp, webhook] });

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(2);
    await expect.element(page.getByTestId("alert-repeat-channel-levels")).toBeVisible();
    await expect.element(page.getByLabelText("Webhook: Pager")).toMatchTextContent("Level 2");
    await expect.element(page.getByLabelText("In-app")).toMatchTextContent("Level 0 (every alert)");
  });

  it("puts a channel back at level 0 when the step with its level is removed", async () => {
    await show({ renotify: withSteps, channels: [webhook] });
    await expect.element(page.getByLabelText("Webhook: Pager")).toMatchTextContent("Level 2");

    await page.getByRole("button", { name: "Remove step 2" }).click();

    await expect
      .element(page.getByLabelText("Webhook: Pager"))
      .toMatchTextContent("Level 0 (every alert)");
    expect(page.getByTestId("alert-repeat-no-first-alert").elements()).toHaveLength(0);
  });

  it("adds a step after the last one, at the next level", async () => {
    await show({ renotify: withSteps, channels: [inApp] });

    await page.getByRole("button", { name: "Add a step" }).click();

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(3);
    await expect.element(page.getByLabelText("After the alert repeats").nth(2)).toHaveValue(5);
  });

  it("removes a step", async () => {
    await show({ renotify: withSteps, channels: [inApp] });

    await page.getByRole("button", { name: "Remove step 1" }).click();

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(1);
  });

  it("disables adding a step at the most steps the engine allows and says why", async () => {
    const full: AlertRenotify = {
      intervalMinutes: 5,
      steps: Array.from({ length: limits.maxRenotifySteps! }, (_, i) => ({
        after: i + 1,
        level: i + 1,
      })),
    };
    await show({ renotify: full, channels: [inApp] });

    await expect.element(page.getByRole("button", { name: "Add a step" })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription(`An alert can have ${limits.maxRenotifySteps} steps at most.`);
  });

  it("refuses an interval that is not a whole number within the served limits, and says why", async () => {
    await show({ renotify: { intervalMinutes: 0, steps: [] }, channels: [inApp] });

    const interval = page.getByLabelText("Minutes between alerts");
    await expect.element(interval).toHaveAttribute("aria-invalid", "true");
    await expect
      .element(interval)
      .toHaveAccessibleDescription(
        `Use a whole number from ${limits.minRenotifyIntervalMinutes} to ${limits.maxRenotifyIntervalMinutes}.`
      );

    await interval.fill("2.5");
    await expect.element(interval).toHaveAttribute("aria-invalid", "true");

    await interval.fill(String(limits.maxRenotifyIntervalMinutes));
    await expect.element(interval).toHaveAttribute("aria-invalid", "false");
  });

  it("refuses a step that does not start after more repeats than the step before it", async () => {
    await show({
      renotify: {
        intervalMinutes: 10,
        steps: [
          { after: 2, level: 1 },
          { after: 2, level: 2 },
        ],
      },
      channels: [inApp],
    });

    const second = page.getByLabelText("After the alert repeats").nth(1);
    await expect.element(second).toHaveAttribute("aria-invalid", "true");
    await expect.element(second).toHaveAccessibleDescription("Use a whole number more than 2.");
    await expect
      .element(page.getByLabelText("After the alert repeats").nth(0))
      .toHaveAttribute("aria-invalid", "false");
  });

  it("disables the levels of a step that are not above the level of the step before it", async () => {
    await show({ renotify: withSteps, channels: [inApp] });

    await page.getByLabelText("times, use").nth(1).click();

    await expect
      .element(page.getByRole("option", { name: "Level 1", exact: true }))
      .toHaveAttribute("data-disabled");
    await expect
      .element(page.getByRole("option", { name: "Level 3", exact: true }))
      .not.toHaveAttribute("data-disabled");
  });

  it("disables adding a step after a step at the highest level and says why", async () => {
    await show({
      renotify: {
        intervalMinutes: 5,
        steps: [{ after: 1, level: limits.maxRenotifyLevel! }],
      },
      channels: [inApp],
    });

    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription(
        `The last step uses level ${limits.maxRenotifyLevel}, the highest level.`
      );
  });

  it("keeps the only channel at level 0 there, and says why", async () => {
    await show({ renotify: withSteps, channels: [inApp, webhook] });

    const first = page.getByLabelText("In-app");
    await expect
      .element(first)
      .toHaveAccessibleDescription(
        "One channel must get the first alert, so the only channel at level 0 stays at level 0."
      );
    await first.click();

    await expect
      .element(page.getByRole("option", { name: "Level 2", exact: true }))
      .toHaveAttribute("data-disabled");
  });

  it("says the first alert goes to no channel when no channel is at level 0", async () => {
    await show({
      renotify: withSteps,
      channels: [{ ...inApp, fromLevel: 1 }, webhook],
    });

    await expect
      .element(page.getByTestId("alert-repeat-no-first-alert"))
      .toMatchTextContent("The first alert goes to no channel. Set one channel to level 0.");
  });

  it("tells a reader who cannot change the rule only that the first alert goes to no channel", async () => {
    await show({
      renotify: withSteps,
      channels: [{ ...inApp, fromLevel: 1 }, webhook],
      canEdit: false,
    });

    const line = page.getByTestId("alert-repeat-no-first-alert");
    await expect.element(line).toMatchTextContent("The first alert goes to no channel.");
    await expect.element(line).not.toMatchTextContent("Set one channel");
  });

  it("says a stopped level 0 channel does not get the first alert, and where the first alert goes", async () => {
    await show({
      renotify: withSteps,
      channels: [
        { ...storedInApp, state: AlertChannelState.Stopped },
        { ...storedWebhook, state: AlertChannelState.Active },
      ],
    });

    await expect
      .element(page.getByLabelText("In-app"))
      .toHaveAccessibleDescription(
        "One channel must get the first alert, so the only channel at level 0 stays at level 0. This channel does not send, so it does not get the first alert."
      );
    await expect
      .element(page.getByTestId("alert-repeat-first-alert-falls-back"))
      .toMatchTextContent(
        "No level 0 channel sends, so the first alert goes to the next level that has a channel that sends."
      );
  });

  it("does not say that a level 0 channel does not send once it has another destination", async () => {
    show({
      renotify: withSteps,
      channels: [
        {
          ...storedWebhook,
          fromLevel: 0,
          state: AlertChannelState.Stopped,
          destination: "https://other.example.test",
        },
        { ...storedInApp, fromLevel: 1, state: AlertChannelState.Active },
      ],
    });

    await expect.element(page.getByLabelText("In-app")).toBeVisible();
    expect(page.getByText(/This channel does not send/).elements()).toHaveLength(0);
    expect(page.getByTestId("alert-repeat-first-alert-falls-back").elements()).toHaveLength(0);
  });

  it("does not say the first alert goes higher while another level 0 channel sends", async () => {
    await show({
      renotify: withSteps,
      channels: [
        { ...storedInApp, state: AlertChannelState.NoRecipient },
        { ...webhook, _uid: "c", fromLevel: 0 },
        { ...storedWebhook, state: AlertChannelState.Active },
      ],
    });

    await expect
      .element(page.getByLabelText("In-app"))
      .toHaveAccessibleDescription(
        "This channel does not send, so it does not get the first alert."
      );
    expect(page.getByTestId("alert-repeat-first-alert-falls-back").elements()).toHaveLength(0);
  });

  it("does not say the first alert goes higher when no channel at a higher level sends", async () => {
    await show({
      renotify: withSteps,
      channels: [
        { ...storedInApp, state: AlertChannelState.Stopped },
        { ...storedWebhook, state: AlertChannelState.Stopped },
      ],
    });

    expect(page.getByTestId("alert-repeat-first-alert-falls-back").elements()).toHaveLength(0);
  });

  it("bounds the interval input, steps and levels by the limits it is given, not by fixed numbers", async () => {
    await show({
      renotify: {
        intervalMinutes: 31,
        steps: [
          { after: 4, level: 2 },
          { after: 5, level: 3 },
        ],
      },
      channels: [inApp],
      options: tight,
    });

    const interval = page.getByLabelText("Minutes between alerts");
    await expect.element(interval).toHaveAttribute("min", "3");
    await expect.element(interval).toHaveAttribute("max", "30");
    await expect.element(interval).toHaveAccessibleDescription("Use a whole number from 3 to 30.");
    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription("An alert can have 2 steps at most.");
    await page.getByLabelText("times, use").first().click();
    expect(page.getByRole("option").elements()).toHaveLength(3);
  });

  it("says a single step is the most in the singular", async () => {
    await show({
      renotify: { intervalMinutes: 10, steps: [{ after: 4, level: 2 }] },
      channels: [inApp],
      options: { ...tight, maxRenotifySteps: 1 },
    });

    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription("An alert can have 1 step at most.");
  });

  it("holds the first step to the fewest repeats and the lowest level the engine serves", async () => {
    await show({
      renotify: { intervalMinutes: 10, steps: [{ after: 2, level: 1 }] },
      channels: [inApp],
      options: tight,
    });

    const after = page.getByLabelText("After the alert repeats");
    await expect.element(after).toHaveAttribute("min", "4");
    await expect.element(after).toHaveAccessibleDescription("Use a whole number, 4 or more.");
    await expect
      .element(page.getByLabelText("times, use"))
      .toHaveAccessibleDescription("Use a level higher than level 1.");
  });

  it("invents no number before the limits load, and leaves the bound to the server", async () => {
    await show({
      renotify: { intervalMinutes: 5000, steps: [] },
      channels: [inApp],
      options: null,
    });

    const interval = page.getByLabelText("Minutes between alerts");
    await expect.element(interval).not.toHaveAttribute("max");
    await expect.element(interval).not.toHaveAttribute("min");
    await expect.element(interval).toHaveAttribute("aria-invalid", "false");
    await expect.element(interval).toHaveAccessibleDescription(/^A whole number of minutes\./);
    expect(page.getByText(/\d+ to \d+/).elements()).toHaveLength(0);
  });

  it("shows a refusal of the interval beside the field, tied to it by aria-describedby", async () => {
    await show({
      renotify: { intervalMinutes: 10, steps: [] },
      channels: [inApp],
      intervalRefusal: "The minutes between alerts must be a whole number from 1 to 5.",
    });

    const interval = page.getByLabelText("Minutes between alerts");
    await expect.element(interval).toHaveAttribute("aria-invalid", "true");
    await expect
      .element(interval)
      .toHaveAccessibleDescription(
        "The minutes between alerts must be a whole number from 1 to 5."
      );
  });
});
