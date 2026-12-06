import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import {
  AlertChannelState,
  ChannelType,
  type AlertRenotify,
} from "@nocturne/api-client";
import RepeatSection from "./RepeatSection.svelte";
import type { ChannelDef } from "./types";

const inApp: ChannelDef = { _uid: "a", channelType: ChannelType.InApp, destination: "" };
const webhook: ChannelDef = {
  _uid: "b",
  channelType: ChannelType.Webhook,
  destination: "https://example.test",
  destinationLabel: "Pager",
  fromLevel: 2,
};

const withSteps: AlertRenotify = {
  intervalMinutes: 10,
  steps: [
    { after: 2, level: 1 },
    { after: 4, level: 2 },
  ],
};

describe("RepeatSection", () => {
  it("shows only the switch while the alert is sent once", async () => {
    render(RepeatSection, { renotify: null, channels: [inApp] });

    await expect
      .element(page.getByRole("switch", { name: "Send the alert again until someone acknowledges it" }))
      .not.toBeChecked();
    expect(page.getByLabelText("Minutes between alerts").elements()).toHaveLength(0);
  });

  it("turns on with an interval and no steps, and hides the channel levels", async () => {
    render(RepeatSection, { renotify: null, channels: [inApp] });

    await page.getByRole("switch", { name: "Send the alert again until someone acknowledges it" }).click();

    await expect.element(page.getByLabelText("Minutes between alerts")).toHaveValue(15);
    expect(page.getByTestId("alert-repeat-channel-levels").elements()).toHaveLength(0);
  });

  it("shows each step and a level choice for each channel when the alert has steps", async () => {
    render(RepeatSection, { renotify: withSteps, channels: [inApp, webhook] });

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(2);
    await expect.element(page.getByTestId("alert-repeat-channel-levels")).toBeVisible();
    await expect.element(page.getByLabelText("Webhook: Pager")).toHaveTextContent("Level 2");
    await expect.element(page.getByLabelText("In-app")).toHaveTextContent("Level 0 (every alert)");
  });

  it("adds a step after the last one, at the next level", async () => {
    render(RepeatSection, { renotify: withSteps, channels: [inApp] });

    await page.getByRole("button", { name: "Add a step" }).click();

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(3);
    await expect.element(page.getByLabelText("After the alert repeats").nth(2)).toHaveValue(5);
  });

  it("removes a step", async () => {
    render(RepeatSection, { renotify: withSteps, channels: [inApp] });

    await page.getByRole("button", { name: "Remove step 1" }).click();

    expect(page.getByTestId("alert-repeat-step").elements()).toHaveLength(1);
  });

  it("disables adding a step at 9 steps and says why", async () => {
    const full: AlertRenotify = {
      intervalMinutes: 5,
      steps: Array.from({ length: 9 }, (_, i) => ({ after: i + 1, level: i + 1 })),
    };
    render(RepeatSection, { renotify: full, channels: [inApp] });

    await expect.element(page.getByRole("button", { name: "Add a step" })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription("An alert can have 9 steps at most.");
  });

  it("refuses an interval that is not a whole number from 1 to 1440, and says why", async () => {
    render(RepeatSection, { renotify: { intervalMinutes: 0, steps: [] }, channels: [inApp] });

    const interval = page.getByLabelText("Minutes between alerts");
    await expect.element(interval).toHaveAttribute("aria-invalid", "true");
    await expect.element(interval).toHaveAccessibleDescription("Use a whole number from 1 to 1440.");

    await interval.fill("2.5");
    await expect.element(interval).toHaveAttribute("aria-invalid", "true");

    await interval.fill("1440");
    await expect.element(interval).toHaveAttribute("aria-invalid", "false");
  });

  it("refuses a step that does not start after more repeats than the step before it", async () => {
    render(RepeatSection, {
      renotify: { intervalMinutes: 10, steps: [{ after: 2, level: 1 }, { after: 2, level: 2 }] },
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
    render(RepeatSection, { renotify: withSteps, channels: [inApp] });

    await page.getByLabelText("times, use").nth(1).click();

    await expect.element(page.getByRole("option", { name: "Level 1", exact: true })).toHaveAttribute("data-disabled");
    await expect
      .element(page.getByRole("option", { name: "Level 3", exact: true }))
      .not.toHaveAttribute("data-disabled");
  });

  it("disables adding a step after a step at level 9 and says why", async () => {
    render(RepeatSection, {
      renotify: { intervalMinutes: 5, steps: [{ after: 1, level: 9 }] },
      channels: [inApp],
    });

    await expect
      .element(page.getByRole("button", { name: "Add a step" }))
      .toHaveAccessibleDescription("The last step uses level 9, the highest level.");
  });

  it("keeps the only channel at level 0 there, and says why", async () => {
    render(RepeatSection, { renotify: withSteps, channels: [inApp, webhook] });

    const first = page.getByLabelText("In-app");
    await expect
      .element(first)
      .toHaveAccessibleDescription("One channel must get the first alert, so the only channel at level 0 stays at level 0.");
    await first.click();

    await expect.element(page.getByRole("option", { name: "Level 2", exact: true })).toHaveAttribute("data-disabled");
  });

  it("says the first alert goes to no channel when no channel is at level 0", async () => {
    render(RepeatSection, { renotify: withSteps, channels: [{ ...inApp, fromLevel: 1 }, webhook] });

    await expect
      .element(page.getByTestId("alert-repeat-no-first-alert"))
      .toHaveTextContent("The first alert goes to no channel. Set one channel to level 0.");
  });

  it("says a stopped level 0 channel does not get the first alert, and where the first alert goes", async () => {
    render(RepeatSection, {
      renotify: withSteps,
      channels: [
        { ...inApp, state: AlertChannelState.Stopped },
        { ...webhook, state: AlertChannelState.Active },
      ],
    });

    await expect
      .element(page.getByLabelText("In-app"))
      .toHaveAccessibleDescription(
        "One channel must get the first alert, so the only channel at level 0 stays at level 0. This channel does not send, so it does not get the first alert."
      );
    await expect
      .element(page.getByTestId("alert-repeat-first-alert-falls-back"))
      .toHaveTextContent(
        "No level 0 channel sends, so the first alert goes to the next level that has a channel that sends."
      );
  });

  it("does not say the first alert goes higher while another level 0 channel sends", async () => {
    render(RepeatSection, {
      renotify: withSteps,
      channels: [
        { ...inApp, state: AlertChannelState.NoRecipient },
        { ...webhook, _uid: "c", fromLevel: 0 },
        { ...webhook, state: AlertChannelState.Active },
      ],
    });

    await expect
      .element(page.getByLabelText("In-app"))
      .toHaveAccessibleDescription(
        "This channel does not send, so it does not get the first alert."
      );
    expect(
      page.getByTestId("alert-repeat-first-alert-falls-back").elements()
    ).toHaveLength(0);
  });

  it("does not say the first alert goes higher when no channel at a higher level sends", async () => {
    render(RepeatSection, {
      renotify: withSteps,
      channels: [
        { ...inApp, state: AlertChannelState.Stopped },
        { ...webhook, state: AlertChannelState.Stopped },
      ],
    });

    expect(
      page.getByTestId("alert-repeat-first-alert-falls-back").elements()
    ).toHaveLength(0);
  });
});
