import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { resetLocalTimeZone, setLocalTimeZone } from "@internationalized/date";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlertConditionType,
  type AlertRuleResponse,
  type ReplayRuleDefinition,
} from "@nocturne/api-client";
import { page as pageState } from "$app/state";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const replayFailure: { error: unknown } = vi.hoisted(() => ({ error: null }));
const asked: { requests: unknown[]; result: unknown } = vi.hoisted(() => ({
  requests: [],
  result: null,
}));
let savedRules: AlertRuleResponse[] = [];
let rulesUnread = false;

const answer = vi.hoisted(() => (request: unknown) => {
  asked.requests.push(request);
  return asked.result ? Promise.resolve(asked.result) : Promise.reject(replayFailure.error);
});

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  replay: answer,
  replayDryRun: answer,
}));
vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () =>
    rulesUnread ? remoteQueryError(new Error("network down")) : remoteQuery(() => savedRules),
}));
// The chart draws the glucose of the window; which rules and window are replayed is under test.
vi.mock("./ReplayChartPlot.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import ReplayPanel from "./ReplayPanel.svelte";

describe("ReplayPanel", () => {
  beforeEach(() => {
    replayFailure.error = new Error("network down");
    asked.requests.length = 0;
    asked.result = null;
    savedRules = [];
    rulesUnread = false;
    sessionStorage.clear();
  });

  it("asks the user to try again when the replay fails for no stated reason", async () => {
    await render(ReplayPanel, {});

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Failed to run replay. Try again.");
  });

  it("shows the reason the server gave for refusing the replay", async () => {
    replayFailure.error = { status: 400, body: { message: "The window is longer than 7 days." } };

    await render(ReplayPanel, {});

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The window is longer than 7 days.");
  });

  describe("the link to Day in review", () => {
    afterEach(() => {
      pageState.data = {};
    });
    const link = page.getByRole("link", { name: "Day in review" });

    it("opens the replayed day for a viewer who may open the report", async () => {
      pageState.data = { user: {}, effectivePermissions: ["*"] };
      await render(ReplayPanel, { initialCustomDate: "2026-02-03" });

      await expect.element(link).toHaveAttribute("href", "/reports/day-in-review?date=2026-02-03");
    });

    it("is not there for a viewer who may not read treatments", async () => {
      pageState.data = {
        user: {},
        effectivePermissions: ["alerts.read", "glucose.read", "devices.read", "reports.read"],
      };
      await render(ReplayPanel, { initialCustomDate: "2026-02-03" });

      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(link).not.toBeInTheDocument();
    });
  });

  const nightLow: ReplayRuleDefinition = {
    id: "R1",
    name: "Night low",
    conditionType: AlertConditionType.Threshold,
    conditionParams: JSON.stringify({ operator: "<", value: 70 }),
  };

  it("lists a rule under test once when it is a saved one", async () => {
    asked.result = {
      windowStart: "2026-03-04T05:00:00Z",
      windowEnd: "2026-03-05T05:00:00Z",
      events: [],
    };
    savedRules = [
      {
        id: "R1",
        name: "Night low",
        conditionType: AlertConditionType.Threshold,
        conditionParams: { operator: "<", value: 70 },
      },
    ];

    await render(ReplayPanel, { rule: nightLow });

    await expect.element(page.getByRole("switch", { name: "Disable Night low" })).toBeVisible();
    expect(page.getByRole("switch", { name: "Disable Night low" }).elements()).toHaveLength(1);
  });

  describe("a saved rule that is off", () => {
    const saved = (id: string, name: string, over: AlertRuleResponse = {}): AlertRuleResponse => ({
      id,
      name,
      isEnabled: true,
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      ...over,
    });
    const switches = () => page.getByRole("switch").elements();
    const nightLowSwitch = () => page.getByRole("switch", { name: "Disable Night low" });

    beforeEach(() => {
      asked.result = {
        windowStart: "2026-03-04T05:00:00Z",
        windowEnd: "2026-03-05T05:00:00Z",
        events: [],
      };
      savedRules = [saved("R1", "Night low", { isEnabled: false }), saved("R2", "Day low")];
    });

    it("is not in the list, as the replay does not run it", async () => {
      await render(ReplayPanel, {});

      await expect.element(page.getByRole("switch", { name: "Disable Day low" })).toBeVisible();
      expect(switches()).toHaveLength(1);
    });

    it("is not in the list that the page gave when the rules cannot be read again", async () => {
      const availableRules = savedRules;
      rulesUnread = true;
      await render(ReplayPanel, { availableRules });

      await expect.element(page.getByRole("switch", { name: "Disable Day low" })).toBeVisible();
      expect(switches()).toHaveLength(1);
    });

    it("is in the list while it is under test", async () => {
      await render(ReplayPanel, { rule: nightLow, editingRuleId: "R1" });

      await expect.element(nightLowSwitch()).toBeVisible();
      expect(switches()).toHaveLength(2);
    });

    it("is still named by the condition of another rule", async () => {
      savedRules[1] = saved("R2", "Day low", {
        conditionType: AlertConditionType.AlertState,
        conditionParams: { alert_id: "R1", state: "firing" },
      });
      await render(ReplayPanel, {});

      await page.getByRole("button", { name: /Day low/ }).click();

      await expect.element(page.getByTestId("rule-leaf")).toMatchTextContent(/Night low/);
    });

    it("leaves a list that says that no alert is on when it was the only one", async () => {
      savedRules = [saved("R1", "Night low", { isEnabled: false })];
      await render(ReplayPanel, {});

      await expect.element(page.getByText("No alert is on.")).toBeVisible();
    });

    it("is not called off with the others when no rule could be read", async () => {
      rulesUnread = true;
      await render(ReplayPanel, {});

      await expect.element(page.getByTestId("rule-sidebar")).toBeInTheDocument();
      expect(page.getByText("No alert is on.").elements()).toHaveLength(0);
    });
  });

  describe("a rule switched off", () => {
    const saved = (id: string, name: string): AlertRuleResponse => ({
      id,
      name,
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
    });
    const request = (index: number) => asked.requests[index] as Record<string, unknown>;
    const turn = (name: string) => page.getByRole("switch", { name }).click();

    beforeEach(() => {
      asked.result = {
        windowStart: "2026-03-04T05:00:00.1234567Z",
        windowEnd: "2026-03-05T05:00:00.1234567Z",
        events: [],
      };
      savedRules = [saved("R1", "Night low"), saved("R2", "Day low")];
    });

    it("is left out of a new replay of the same window, and comes back", async () => {
      await render(ReplayPanel, {});
      await turn("Disable Night low");

      await expect.poll(() => asked.requests).toHaveLength(2);
      expect(request(0).excludedRuleIds).toBeUndefined();
      expect(request(1)).toMatchObject({
        from: "2026-03-04T05:00:00.123Z",
        to: "2026-03-05T05:00:00.123Z",
        excludedRuleIds: ["R1"],
      });

      await turn("Enable Night low");
      await expect.poll(() => asked.requests).toHaveLength(3);
      expect(request(2).excludedRuleIds).toBeUndefined();
    });

    it("is left out of the replay of a rule under test, which can be that rule", async () => {
      await render(ReplayPanel, { rule: nightLow, editingRuleId: "R1" });
      await turn("Disable Night low");

      await expect.poll(() => asked.requests).toHaveLength(2);
      expect(request(1)).toMatchObject({ rule: nightLow, excludedRuleIds: ["R1"] });
    });

    it("keeps the replay on screen while the next one runs, and then shows both switches that moved", async () => {
      await render(ReplayPanel, {});
      const first = asked.result;
      const waiting = Promise.withResolvers<unknown>();
      await expect.element(page.getByRole("switch", { name: "Disable Night low" })).toBeVisible();
      asked.result = waiting.promise;
      await turn("Disable Night low");
      await expect.element(page.getByText("Running…")).toBeVisible();
      await turn("Disable Day low");
      expect(asked.requests).toHaveLength(2);

      asked.result = first;
      waiting.resolve(first);

      await expect.poll(() => asked.requests).toHaveLength(3);
      expect(request(2).excludedRuleIds).toEqual(["R1", "R2"]);
    });

    it("is left out of the first replay of the next visit in the tab", async () => {
      const { unmount } = await render(ReplayPanel, {});
      await turn("Disable Night low");
      await expect.poll(() => asked.requests).toHaveLength(2);
      await unmount();

      await render(ReplayPanel, {});

      await expect.poll(() => asked.requests).toHaveLength(3);
      expect(request(2).excludedRuleIds).toEqual(["R1"]);
      await expect.element(page.getByRole("switch", { name: "Enable Night low" })).toBeVisible();
      expect(asked.requests).toHaveLength(3);
    });

    it("goes back on when the new replay fails, and can be switched off again", async () => {
      await render(ReplayPanel, {});
      const first = asked.result;
      await expect.element(page.getByRole("switch", { name: "Disable Night low" })).toBeVisible();
      asked.result = null;
      await turn("Disable Night low");

      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(page.getByRole("switch", { name: "Disable Night low" })).toBeVisible();
      expect(asked.requests).toHaveLength(2);

      asked.result = first;
      await turn("Disable Night low");
      await expect.poll(() => asked.requests).toHaveLength(3);
      expect(request(2).excludedRuleIds).toEqual(["R1"]);
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });

    it("is left out of the window on screen while only one hour of a new window is set", async () => {
      await render(ReplayPanel, {});
      await expect.element(page.getByRole("switch", { name: "Disable Night low" })).toBeVisible();
      await page.getByLabelText("From").fill("10:00");
      await turn("Disable Night low");

      await expect.poll(() => asked.requests).toHaveLength(2);
      expect(request(1)).toMatchObject({
        from: "2026-03-04T05:00:00.123Z",
        to: "2026-03-05T05:00:00.123Z",
        excludedRuleIds: ["R1"],
      });

      await page.getByLabelText("To", { exact: true }).fill("11:00");
      await expect.poll(() => asked.requests).toHaveLength(3);
      expect(request(2).excludedRuleIds).toEqual(["R1"]);
      expect(request(2).from).not.toBe(request(1).from);
    });
  });

  describe("for a person in New York", () => {
    // The date library keeps the first zone it read, which can be the machine's.
    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/New_York" });
      setLocalTimeZone("America/New_York");
    });
    afterEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
      resetLocalTimeZone();
    });

    it.each([
      ["the saved rules", undefined],
      ["a rule under test", nightLow],
    ])("replays %s on the picked day, cut in the person's zone", async (_which, rule) => {
      await render(ReplayPanel, { initialCustomDate: "2026-03-04", rule });

      await expect.element(page.getByRole("button", { name: "Mar 4, 2026" })).toBeVisible();
      await expect.poll(() => asked.requests).toHaveLength(1);
      expect(asked.requests[0]).toEqual({
        date: "2026-03-04",
        timezone: "America/New_York",
        from: undefined,
        to: undefined,
        ...(rule && { rule }),
      });
    });

    it("replays the night, once both of its hours are set, when the end is before the start", async () => {
      await render(ReplayPanel, { initialCustomDate: "2026-03-04" });
      await expect.element(page.getByRole("alert")).toBeVisible();

      await page.getByLabelText("From").fill("22:00");
      await page.getByLabelText("To", { exact: true }).fill("06:00");

      await expect.poll(() => asked.requests).toHaveLength(2);
      expect(asked.requests[1]).toEqual({
        date: undefined,
        timezone: "America/New_York",
        from: "2026-03-05T03:00:00.000Z",
        to: "2026-03-05T11:00:00.000Z",
      });
    });
  });

  it.each(["Pacific/Kiritimati", "Pacific/Niue"])(
    "links the picked day by its name, whatever the patient's zone: %s",
    async (reportTimeZone) => {
      const { data } = pageState;
      pageState.data = { user: {}, effectivePermissions: ["*"], reportTimeZone };
      try {
        await render(ReplayPanel, { initialCustomDate: "2026-03-15" });

        await expect
          .element(page.getByRole("link", { name: "Day in review" }))
          .toHaveAttribute("href", "/reports/day-in-review?date=2026-03-15");
      } finally {
        pageState.data = data;
      }
    }
  );
});
