import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import {
  AlertChannelState,
  AlertRuleSeverity,
  ChannelType,
  type AlertRuleChannelResponse,
  type AlertRuleResponse,
  type AlertRuleSettingOptionsResponse,
} from "@nocturne/api-client";
import AlertRuleRow from "./AlertRuleRow.svelte";
import { words } from "#lib/test-utils/words.js";

function channel(
  id: string,
  type: ChannelType,
  state?: AlertChannelState
): AlertRuleChannelResponse {
  return { id, channelType: type, state };
}

function rule(channels: AlertRuleChannelResponse[]): AlertRuleResponse {
  return {
    id: "rule-1",
    name: "Low",
    isEnabled: true,
    severity: AlertRuleSeverity.Warning,
    conditionType: "threshold",
    conditionParams: { operator: "<", value: 70 },
    channels,
  } as AlertRuleResponse;
}

async function show(
  channels: AlertRuleChannelResponse[],
  extra: {
    conditionIssues?: AlertRuleResponse["conditionIssues"];
    options?: AlertRuleSettingOptionsResponse;
    reviewReasons?: string[];
    leftOnRelay?: boolean;
    canManage?: boolean;
    onOpen?: () => void;
  } = {}
) {
  return render(AlertRuleRow, {
    rule: {
      ...rule(channels),
      conditionIssues: extra.conditionIssues,
      reviewReasons: extra.reviewReasons,
      leftOnRelay: extra.leftOnRelay,
    },
    options: extra.options,
    canManage: extra.canManage ?? true,
    isToggling: false,
    isDeleting: false,
    isTesting: false,
    onSetEnabled: () => {},
    onOpen: extra.onOpen ?? (() => {}),
    onDelete: () => {},
    onTestFire: () => {},
  });
}

describe("AlertRuleRow channel state", () => {
  it("marks a channel that does not send and counts one in words", async () => {
    await page.viewport(1280, 900);
    await show([
      channel("a", ChannelType.InApp, AlertChannelState.Active),
      channel("c", ChannelType.ResendEmail, AlertChannelState.Active),
      channel("d", ChannelType.SlackChannel, AlertChannelState.Active),
      channel("b", ChannelType.Webhook, AlertChannelState.Stopped),
    ]);

    await expect.element(page.getByText("1 channel is not sending.")).toBeVisible();
    await expect.element(page.getByTestId("channel-not-sending")).toBeInTheDocument();
    expect(page.getByTestId("channel-not-sending").elements()).toHaveLength(1);
  });

  it("counts several channels that do not send", async () => {
    await page.viewport(1280, 900);
    await show([
      channel("a", ChannelType.InApp, AlertChannelState.NoRecipient),
      channel("b", ChannelType.Webhook, AlertChannelState.Stopped),
      channel("c", ChannelType.ResendEmail, AlertChannelState.Active),
    ]);

    await expect.element(page.getByText("2 channels are not sending.")).toBeVisible();
    expect(page.getByTestId("channel-not-sending").elements()).toHaveLength(2);
  });

  it("states nothing when every channel sends", async () => {
    await page.viewport(1280, 900);
    await show([channel("a", ChannelType.InApp, AlertChannelState.Active)]);

    await expect.element(page.getByText("Low", { exact: true })).toBeVisible();
    expect(page.getByText(/not sending/).elements()).toHaveLength(0);
    expect(page.getByTestId("channel-not-sending").elements()).toHaveLength(0);
  });

  it("states nothing for channels the API gave no state", async () => {
    await page.viewport(1280, 900);
    await show([channel("a", ChannelType.InApp), channel("b", ChannelType.Webhook)]);

    await expect.element(page.getByText("Low", { exact: true })).toBeVisible();
    expect(page.getByText(/not sending/).elements()).toHaveLength(0);
    expect(page.getByTestId("channel-not-sending").elements()).toHaveLength(0);
  });

  it("does not raise the review badge for a channel that does not send", async () => {
    await page.viewport(1280, 900);
    await show([channel("b", ChannelType.Webhook, AlertChannelState.Stopped)]);

    await expect.element(page.getByText("1 channel is not sending.")).toBeVisible();
    expect(page.getByText("Needs review").elements()).toHaveLength(0);
  });
});

describe("AlertRuleRow hold", () => {
  it("states that the rule waits, since when, and each fact it waits for", async () => {
    await page.viewport(1280, 900);
    await render(AlertRuleRow, {
      rule: {
        ...rule([]),
        hold: {
          since: "2026-01-05T12:05:00Z",
          facts: [
            { fact: "glucose", reason: "stale" },
            { fact: "warp_core", reason: "melted" },
          ],
        },
      } as AlertRuleResponse,
      canManage: true,
      isToggling: false,
      isDeleting: false,
      isTesting: false,
      onSetEnabled: () => {},
      onOpen: () => {},
      onDelete: () => {},
      onTestFire: () => {},
    });

    await expect.element(page.getByText("Waiting", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/^Waiting for usable data since /)).toBeVisible();
    await expect.element(page.getByText("Glucose readings: too old")).toBeVisible();
    await expect.element(page.getByText("warp_core: melted")).toBeVisible();
  });

  it("states no hold for a rule that is not held", async () => {
    await page.viewport(1280, 900);
    await show([]);

    await expect.element(page.getByRole("button", { name: "Low", exact: true })).toBeVisible();
    expect(page.getByTestId("rule-hold").elements()).toHaveLength(0);
    expect(page.getByText("Waiting", { exact: true }).elements()).toHaveLength(0);
  });
});

describe("AlertRuleRow held back", () => {
  const showHeldBack = (heldBackBy: AlertRuleResponse["heldBackBy"]) =>
    render(AlertRuleRow, {
      rule: { ...rule([]), heldBackBy } as AlertRuleResponse,
      canManage: true,
      isToggling: false,
      isDeleting: false,
      isTesting: false,
      onSetEnabled: () => {},
      onOpen: () => {},
      onDelete: () => {},
      onTestFire: () => {},
    });

  it("names each alert that holds the rule back, and since when", async () => {
    await page.viewport(1280, 900);
    await showHeldBack([
      { alertRuleId: "a", name: "Urgent low", since: "2026-01-05T12:05:00Z" },
      { alertRuleId: "b", name: "Fast fall", since: "2026-01-05T12:10:00Z" },
    ]);

    await expect.element(page.getByText("Held back", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/^Held back by "Urgent low" since /)).toBeVisible();
    await expect.element(page.getByText(/^Held back by "Fast fall" since /)).toBeVisible();
  });

  it("says nothing for a rule that no alert holds back", async () => {
    await page.viewport(1280, 900);
    await showHeldBack([]);

    await expect.element(page.getByRole("button", { name: "Low", exact: true })).toBeVisible();
    expect(page.getByText(/Held back/).elements()).toHaveLength(0);
  });
});

describe("AlertRuleRow stored repeat issue", () => {
  const issues = [
    {
      scope: "renotify",
      path: "renotify",
      reason: "out_of_range",
      field: "interval_minutes",
    },
  ];
  const channels = [channel("a", ChannelType.InApp, AlertChannelState.Active)];

  it("names the limits the engine serves", async () => {
    await page.viewport(1280, 900);
    await show(channels, {
      conditionIssues: issues,
      options: {
        minRenotifyIntervalMinutes: 3,
        maxRenotifyIntervalMinutes: 30,
      },
    });

    await expect.element(page.getByText(/must be a whole number from 3 to 30\./)).toBeVisible();
  });

  it("names no limit before the engine serves them, and does not call the value malformed", async () => {
    await page.viewport(1280, 900);
    await show(channels, { conditionIssues: issues });

    await expect
      .element(page.getByText(/The minutes between alerts are out of range\./))
      .toBeVisible();
  });
});

describe("AlertRuleRow for each kind of reader", () => {
  const needsWork = {
    reviewReasons: ["condition_type_unrecognized", "severity_unrecognized"],
    conditionIssues: [{ path: "", reason: "field_missing", field: "value" }],
    leftOnRelay: true,
  };
  const wrong = [
    "Nocturne does not know the severity of this rule, so the rule shows it as critical.",
    "Nocturne does not know the condition type of this rule, so the rule does not run.",
    "A condition is missing a setting it needs.",
    "This urgent low alert first goes only to channels that use Nocturne Relay.",
  ];
  const fixes = [
    "Check its severity and save it.",
    "Edit its conditions and save it.",
    "Fill it in and save again.",
    "Add a channel that does not use Nocturne Relay.",
  ];

  it("tells a reader who can change the rule what is wrong and what to do", async () => {
    await page.viewport(1280, 900);
    await show([], needsWork);

    for (const sentence of [...wrong, ...fixes])
      await expect.element(page.getByText(words(sentence))).toBeVisible();
    await page.getByRole("button", { name: "Row actions" }).click();
    await expect.element(page.getByRole("menuitem", { name: "Edit" })).toBeVisible();
  });

  it("tells a reader who cannot change the rule only what is wrong", async () => {
    await page.viewport(1280, 900);
    await show([], { ...needsWork, canManage: false });

    await expect.element(page.getByText("Needs review")).toBeVisible();
    for (const sentence of wrong)
      await expect.element(page.getByText(words(sentence))).toBeVisible();
    for (const sentence of fixes)
      expect(page.getByText(words(sentence)).elements()).toHaveLength(0);
  });

  it("shows no actions to a reader who cannot change the rule, and still opens it", async () => {
    await page.viewport(1280, 900);
    const onOpen = vi.fn();
    await show([], { canManage: false, onOpen });

    await page.getByRole("button", { name: "Low", exact: true }).click();
    expect(onOpen).toHaveBeenCalledOnce();
    expect(page.getByRole("button", { name: "Row actions" }).elements()).toHaveLength(0);
    expect(page.getByRole("switch").elements()).toHaveLength(0);
  });
});
