import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import {
  FlagRuleSource,
  GlucoseDirection,
  GlucoseStatus,
  NotificationUrgency,
  TenantOverviewAttentionKind,
  type TenantOverviewAttention,
  type TenantOverviewItem,
} from "@nocturne/api-client";
vi.mock("#lib/api/generated/flagRules.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getFlagRuleFacts: (await import("./flag-rule-fixtures.js")).flagRuleFactsQuery,
}));

import AttentionReasons from "./AttentionReasons.svelte";
import { makePerson } from "./people-fixtures.js";
import { makeRuleReason, ruleAttention } from "./flag-rule-fixtures.js";

async function renderReason(
  reason: TenantOverviewAttention,
  overrides: Partial<TenantOverviewItem> = {}
) {
  await render(AttentionReasons, {
    props: { person: makePerson({ attention: [reason], ...overrides }) },
  });
  await expect.element(page.getByTestId("attention-reasons")).toBeVisible();
}

describe("AttentionReasons", () => {
  const ward = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };

  it("states a team's rule as a short fact under a neutral flag, with no alarm colour and no level prefix", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            ruleAttention(
              makeRuleReason({ source: FlagRuleSource.Team, team: ward }),
              NotificationUrgency.Hazard
            ),
          ],
        }),
      },
    });

    const flags = page.getByTestId("attention-flags");
    await expect.element(flags).toBeVisible();
    const item = flags.element();
    expect(item.querySelector('[aria-hidden="true"].line-clamp-2')?.textContent?.trim()).toBe(
      "Below 70 6.5% (14 days)Hazard"
    );
    expect(item.querySelector("svg.lucide-flag")?.getAttribute("class")).toContain(
      "text-muted-foreground"
    );
    expect(item.querySelector("svg.lucide-triangle-alert")).toBeNull();
    expect(item.className).not.toMatch(/severity/);
    expect(item.textContent).not.toMatch(/Hazard:|Warning:/);
    expect(item.textContent).not.toContain("Yours");
  });

  it("keeps the full sentence, the details and the team as the description and the tooltip", async () => {
    const reason = makeRuleReason({ source: FlagRuleSource.Team, team: ward, coverage: 40 });
    await render(AttentionReasons, {
      props: { person: makePerson({ attention: [ruleAttention(reason)] }) },
    });

    const item = page.getByTestId("attention-flags").element();
    expect(item.querySelector(".sr-only")?.textContent?.replace(/\s+/g, " ").trim()).toBe(
      "Time below consensus range: 6.5% in the last 14 days. Rule: above 4%. Limited data: sensor worn 40% of the time. Team: Ward 4."
    );
    expect(item.getAttribute("title")).toBe(
      "Time below consensus range: 6.5% in the last 14 days. Rule: above 4%\nLimited data: sensor worn 40% of the time\nTeam: Ward 4"
    );
  });

  it("marks the viewer's own rule as theirs, and joins the facts with a middle dot", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            ruleAttention(
              makeRuleReason({
                field: "timeInRangePercent",
                value: 43,
                source: FlagRuleSource.Team,
                team: ward,
              })
            ),
            ruleAttention(makeRuleReason()),
          ],
        }),
      },
    });

    const summary = page
      .getByTestId("attention-flags")
      .element()
      .querySelector('[aria-hidden="true"].line-clamp-2')!;
    const phrases = [...summary.querySelectorAll(":scope > span.whitespace-nowrap")];
    expect(phrases.map((phrase) => phrase.textContent?.trim())).toEqual([
      "TIR 43% (14 days)",
      "Below 70 6.5% (14 days)Yours",
    ]);
    expect(phrases[1].querySelector('[data-slot="badge"]')?.textContent?.trim()).toBe("Yours");
    expect(summary.textContent).toContain("·");
    expect(page.getByTestId("attention-flags").element().getAttribute("title")).not.toContain(
      "(your rule"
    );
  });

  it("marks a fact judged on limited data with the limited-data icon, and a warning with no level word", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({ attention: [ruleAttention(makeRuleReason({ coverage: 40 }))] }),
      },
    });

    const item = page.getByTestId("attention-flags").element();
    await expect.element(page.getByTestId("attention-flag-limited")).toBeInTheDocument();
    expect(
      item.querySelector('[data-testid="attention-flag-limited"]')?.getAttribute("class")
    ).toContain("lucide-circle-dashed");
    expect(item.querySelector('[aria-hidden="true"].line-clamp-2')?.textContent).not.toMatch(
      /Warning|Hazard/
    );
  });

  it("shows no limited-data icon for a fact judged on enough data", async () => {
    await render(AttentionReasons, {
      props: { person: makePerson({ attention: [ruleAttention(makeRuleReason())] }) },
    });

    await expect.element(page.getByTestId("attention-flags")).toBeVisible();
    expect(page.getByTestId("attention-flag-limited").elements()).toHaveLength(0);
  });

  it("states one fact over two periods with each period, so the two figures do not read as one", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            ruleAttention(
              makeRuleReason({ value: 2, days: 1, source: FlagRuleSource.Team, team: ward })
            ),
            ruleAttention(makeRuleReason({ value: 6.2, source: FlagRuleSource.Team, team: ward })),
          ],
        }),
      },
    });

    const summary = page
      .getByTestId("attention-flags")
      .element()
      .querySelector('[aria-hidden="true"].line-clamp-2')!;
    expect(
      [...summary.querySelectorAll(":scope > span.whitespace-nowrap")].map((phrase) =>
        phrase.textContent?.trim()
      )
    ).toEqual(["Below 70 2% (1 day)", "Below 70 6.2% (14 days)"]);
  });

  it("states the no-data reason alone when a rule states the same fact", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            {
              kind: TenantOverviewAttentionKind.NoRecentReading,
              level: NotificationUrgency.Warn,
              minutesSinceReading: 300,
            },
            ruleAttention(
              makeRuleReason({
                dataset: "current_status",
                field: "hoursSinceReading",
                unit: "h",
                value: 5,
                days: undefined,
              })
            ),
          ],
        }),
      },
    });

    await expect.element(page.getByText("No data for 5 h")).toBeVisible();
    expect(page.getByTestId("attention-flags").elements()).toHaveLength(0);
  });

  it("states the live reasons before the flags", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            ruleAttention(makeRuleReason(), NotificationUrgency.Urgent),
            { kind: TenantOverviewAttentionKind.ActiveAlert, level: NotificationUrgency.Info },
          ],
          activeAlertCount: 1,
        }),
      },
    });

    const items = page.getByRole("listitem").elements();
    expect(items[0].textContent).toContain("1 active alert");
    expect(items[1].getAttribute("data-testid")).toBe("attention-flags");
  });

  it("states only the first live reason on one line when compact, and the flags only with no live reason", async () => {
    const ruled = ruleAttention(makeRuleReason());
    const alert: TenantOverviewAttention = {
      kind: TenantOverviewAttentionKind.ActiveAlert,
      level: NotificationUrgency.Warn,
    };
    const both = await render(AttentionReasons, {
      props: {
        person: makePerson({ attention: [ruled, alert], activeAlertCount: 1 }),
        compact: true,
      },
    });

    await expect.element(page.getByText("1 active alert")).toBeVisible();
    expect(page.getByTestId("attention-flags").elements()).toHaveLength(0);
    await both.unmount();

    await render(AttentionReasons, {
      props: { person: makePerson({ attention: [ruled] }), compact: true },
    });
    const summary = page
      .getByTestId("attention-flags")
      .element()
      .querySelector('[aria-hidden="true"]:not(svg)')!;
    expect(summary.className).toContain("truncate");
  });

  it("states only the live reasons in a roster row, which shows the flags and the alerts as marks", async () => {
    const tracker: TenantOverviewAttention = {
      kind: TenantOverviewAttentionKind.TrackerDue,
      level: NotificationUrgency.Warn,
      trackerName: "Sensor",
      hoursUntilEvent: 3,
    };
    const alert: TenantOverviewAttention = {
      kind: TenantOverviewAttentionKind.ActiveAlert,
      level: NotificationUrgency.Warn,
      alertNames: ["High"],
    };
    const both = await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [ruleAttention(makeRuleReason()), alert, tracker],
          activeAlertCount: 1,
        }),
        row: true,
      },
    });

    await expect.element(page.getByText("Sensor due in 3 h")).toBeVisible();
    expect(page.getByRole("listitem").elements()).toHaveLength(1);
    expect(page.getByTestId("attention-flags").elements()).toHaveLength(0);
    await both.unmount();

    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [ruleAttention(makeRuleReason()), alert],
          activeAlertCount: 1,
        }),
        row: true,
      },
    });
    expect(page.getByTestId("attention-reasons").elements()).toHaveLength(0);
  });

  it("states each flag in full with its details and links the team's page where it may link", async () => {
    const reason = makeRuleReason({
      source: FlagRuleSource.Team,
      team: ward,
      bound: { low: 70, high: 180, variesOverDay: false },
    });
    await render(AttentionReasons, {
      props: {
        person: makePerson({ attention: [ruleAttention(reason)] }),
        detailed: true,
        linkTeams: true,
      },
    });

    const flag = page.getByTestId("attention-flag");
    await expect
      .element(flag)
      .toMatchTextContent(/Time below consensus range: 6\.5% in the last 14 days\. Rule: above 4%/);
    await expect.element(flag).toMatchTextContent(/Own range 70\D+180 mg\/dL/);
    const team = page.getByTestId("attention-rule-team");
    await expect.element(team).toMatchTextContent("Team: Ward 4");
    expect(team.element().getAttribute("href")).toBe("/people/rules");
    expect(flag.element().querySelector("span.font-medium")).not.toBeNull();
    expect(flag.element().querySelector('[data-slot="badge"]')).toBeNull();
  });

  it("states a hazard rule's level word beside its sentence in full", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [ruleAttention(makeRuleReason(), NotificationUrgency.Hazard)],
        }),
        detailed: true,
      },
    });

    const flag = page.getByTestId("attention-flag");
    await expect.element(flag).toBeVisible();
    expect(flag.element().querySelector('[data-slot="badge"]')?.textContent?.trim()).toBe("Hazard");
  });

  it("names the team as text in full where it may not link, and no team for the viewer's own rule", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            ruleAttention(
              makeRuleReason({ source: FlagRuleSource.Team, team: ward }),
              NotificationUrgency.Info
            ),
            ruleAttention(
              makeRuleReason({ field: "timeInRangePercent", label: "Time in consensus range" })
            ),
          ],
        }),
        detailed: true,
      },
    });

    const team = page.getByTestId("attention-rule-team");
    await expect.element(team).toMatchTextContent("Team: Ward 4");
    expect(team.element().tagName).toBe("SPAN");
    expect(page.getByTestId("attention-rule-team").elements()).toHaveLength(1);
    await expect.element(page.getByText("Your rule: above 4%", { exact: false })).toBeVisible();
    expect(
      page.getByTestId("attention-flag").first().element().querySelector("span.font-medium")
    ).toBeNull();
  });

  it("names the status and the direction of an out-of-range reading", async () => {
    await renderReason(
      {
        kind: TenantOverviewAttentionKind.GlucoseOutOfRange,
        level: NotificationUrgency.Urgent,
      },
      {
        status: GlucoseStatus.Low,
        latest: { mgdl: 62, direction: GlucoseDirection.SingleDown },
      }
    );

    await expect.element(page.getByText("Low, falling")).toBeVisible();
  });

  it("says Very high for an urgent high status", async () => {
    await renderReason(
      {
        kind: TenantOverviewAttentionKind.GlucoseOutOfRange,
        level: NotificationUrgency.Hazard,
      },
      {
        status: GlucoseStatus.UrgentHigh,
        latest: { mgdl: 290, direction: GlucoseDirection.SingleUp },
      }
    );

    await expect.element(page.getByText("Very high, rising")).toBeVisible();
  });

  it("names the status alone when the reading has no direction", async () => {
    await renderReason(
      {
        kind: TenantOverviewAttentionKind.GlucoseOutOfRange,
        level: NotificationUrgency.Urgent,
      },
      {
        status: GlucoseStatus.Low,
        latest: { mgdl: 62, direction: GlucoseDirection.None },
      }
    );

    await expect
      .element(page.getByTestId("attention-reasons"))
      .toMatchTextContent(/^Urgent:\s*Low$/);
  });

  it.each([
    [47, "No data for 47 min"],
    [180, "No data for 3 h"],
    [7200, "No data for 5 days"],
  ])("states %i minutes without a reading as %s", async (minutes, phrase) => {
    await renderReason({
      kind: TenantOverviewAttentionKind.NoRecentReading,
      level: NotificationUrgency.Info,
      minutesSinceReading: minutes,
    });

    await expect.element(page.getByText(phrase)).toBeVisible();
  });

  it("states No data when the time since the reading is unknown", async () => {
    await renderReason({
      kind: TenantOverviewAttentionKind.NoRecentReading,
      level: NotificationUrgency.Info,
    });

    await expect.element(page.getByText("No data", { exact: true })).toBeVisible();
  });

  it.each([
    [1, "1 active alert"],
    [3, "3 active alerts"],
  ])("counts %i active alerts from the person", async (count, phrase) => {
    await renderReason(
      {
        kind: TenantOverviewAttentionKind.ActiveAlert,
        level: NotificationUrgency.Warn,
      },
      { activeAlertCount: count }
    );

    await expect.element(page.getByText(phrase)).toBeVisible();
  });

  it.each([
    [["Signal Loss"], "Alert: Signal Loss"],
    [["Urgent Low", "Signal Loss"], "Alerts: Urgent Low, Signal Loss"],
  ])("names the active alerts %j", async (alertNames, phrase) => {
    await renderReason(
      {
        kind: TenantOverviewAttentionKind.ActiveAlert,
        level: NotificationUrgency.Warn,
        alertNames,
      },
      { activeAlertCount: alertNames.length }
    );

    await expect.element(page.getByText(phrase)).toBeVisible();
  });

  it("says when a tracker is due", async () => {
    await renderReason({
      kind: TenantOverviewAttentionKind.TrackerDue,
      level: NotificationUrgency.Warn,
      trackerName: "Sensor",
      hoursUntilEvent: 3,
    });

    await expect.element(page.getByText("Sensor due in 3 h")).toBeVisible();
  });

  it("says when a tracker is overdue", async () => {
    await renderReason({
      kind: TenantOverviewAttentionKind.TrackerDue,
      level: NotificationUrgency.Urgent,
      trackerName: "Cannula",
      hoursUntilEvent: -2,
    });

    await expect.element(page.getByText("Cannula overdue")).toBeVisible();
  });

  it("carries a warning icon and a spoken level for warn and above, not colour alone", async () => {
    await renderReason({
      kind: TenantOverviewAttentionKind.ActiveAlert,
      level: NotificationUrgency.Hazard,
    });

    await expect.element(page.getByText("Hazard:")).toBeInTheDocument();
    expect(
      page.getByTestId("attention-reasons").element().querySelector("svg.lucide-triangle-alert")
    ).not.toBeNull();
  });

  it("marks a missing reading with the history icon, a spoken level and no warning icon", async () => {
    await renderReason({
      kind: TenantOverviewAttentionKind.NoRecentReading,
      level: NotificationUrgency.Urgent,
      minutesSinceReading: 90,
    });

    const list = page.getByTestId("attention-reasons").element();
    await expect.element(page.getByText("Urgent:")).toBeInTheDocument();
    expect(list.querySelector("svg.lucide-history")).not.toBeNull();
    expect(list.querySelector("svg.lucide-triangle-alert")).toBeNull();
    expect(list.querySelector("li")?.className).toMatch(/text-muted-foreground/);
  });

  it("renders nothing for a reason kind the web does not know", async () => {
    await render(AttentionReasons, {
      props: {
        person: makePerson({
          attention: [
            {
              kind: "SomethingNew" as TenantOverviewAttentionKind,
              level: NotificationUrgency.Hazard,
            },
            {
              kind: TenantOverviewAttentionKind.ActiveAlert,
              level: NotificationUrgency.Info,
            },
          ],
          activeAlertCount: 1,
        }),
      },
    });

    await expect.element(page.getByText("1 active alert")).toBeVisible();
    expect(page.getByRole("listitem").elements()).toHaveLength(1);
    expect(page.getByText("Hazard:").elements()).toHaveLength(0);
  });
});
