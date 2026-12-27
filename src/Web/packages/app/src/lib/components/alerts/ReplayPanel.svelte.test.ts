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
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const replayFailure: { error: unknown } = vi.hoisted(() => ({ error: null }));
const asked: { requests: unknown[]; result: unknown } = vi.hoisted(() => ({
  requests: [],
  result: null,
}));
let savedRules: AlertRuleResponse[] = [];

const answer = vi.hoisted(() => (request: unknown) => {
  asked.requests.push(request);
  return asked.result ? Promise.resolve(asked.result) : Promise.reject(replayFailure.error);
});

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  replay: answer,
  replayDryRun: answer,
}));
vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () => remoteQuery(() => savedRules),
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
      pageState.data = { reportTimeZone };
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
