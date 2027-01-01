import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { tick } from "svelte";
import { page as pageState } from "$app/state";
import {
  ChartColor,
  FlagFactGlucose,
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalUncheckableReason,
  type CustomReportRunResponse,
  type GoalsResponse,
} from "@nocturne/api-client";
import { shownAddress } from "#lib/navigation/shown-address.js";
import { livePage, reloadPageData } from "#lib/test-stubs/live-page.js";
import { formatMediumDate } from "#lib/utils/formatting.js";
import {
  CLINICIAN,
  DAY_MS,
  NOW,
  VIEWER,
  makeGoal,
  makeGoals,
  makeProgress,
  makeTrajectoryRun,
} from "./goal-fixtures.js";

const goals = $state<{ data: GoalsResponse | undefined; error: unknown }>({
  data: undefined,
  error: undefined,
});
const trajectory = $state<{ data: CustomReportRunResponse | undefined; error: unknown }>({
  data: undefined,
  error: undefined,
});
const asked = vi.hoisted(() => ({
  requests: [] as { goalId: string; field: string; days: number; since: number }[],
}));

vi.mock("#lib/api/generated/goals.generated.remote.js", async () => {
  const { remoteQuery, pendingQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getGoals: () => remoteQuery(() => goals.data, { error: () => goals.error }),
    getGoalFacts: pendingQuery,
    getGoalFigure: pendingQuery,
    createGoal: vi.fn(),
    proposeNextStep: vi.fn(),
    acceptGoal: vi.fn(),
    declineGoal: vi.fn(),
    retireGoal: vi.fn(),
  };
});

vi.mock("#lib/api/goal-trajectory.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getGoalTrajectory: (request: (typeof asked.requests)[number]) => {
      asked.requests.push(request);
      return remoteQuery(() => trajectory.data, {
        error: () => trajectory.error,
      });
    },
  };
});

import GoalsPage from "./GoalsPage.svelte";

const TIR = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const TBR = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const CV = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
const TAR = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";

const proposal = () =>
  makeGoal({
    id: TAR,
    field: "timeAbove",
    label: "Time above range",
    color: ChartColor.GlucoseHigh,
    range: { low: 180, variesOverDay: false },
    comparison: GoalComparison.AtMost,
    value: 30,
    dueOn: "2027-04-01",
    state: GoalState.Proposed,
    progress: makeProgress({ value: 39, distance: 9, change: -2 }),
    proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
    agreedBy: undefined,
    agreedAt: undefined,
    steps: [],
    record: [
      {
        kind: GoalEventKind.Proposed,
        subjectId: CLINICIAN,
        name: "Dr. Lena Ortiz",
        at: "2026-11-27T09:00:00Z",
      },
    ],
  });

/**
 * Time in range not met, time below range met and reached, CV not met, and a proposal for time
 * above range.
 */
function fourGoals() {
  return [
    makeGoal({ id: TIR, dueOn: "2027-03-01" }),
    makeGoal({
      id: TBR,
      field: "timeBelow",
      label: "Time below range",
      color: ChartColor.GlucoseLow,
      scaleMax: 10,
      range: { high: 70, variesOverDay: false },
      comparison: GoalComparison.AtMost,
      value: 4,
      reachedAt: "2026-10-03T03:00:00Z",
      progress: makeProgress({
        outcome: GoalOutcome.Met,
        met: true,
        value: 2.8,
        distance: -1.2,
        change: -0.1,
      }),
      record: [
        { kind: GoalEventKind.Reached, at: "2026-10-03T03:00:00Z" },
        {
          kind: GoalEventKind.Set,
          subjectId: VIEWER,
          name: "Sam Reader",
          at: "2026-08-10T09:00:00Z",
        },
      ],
      steps: [],
    }),
    makeGoal({
      id: CV,
      field: "cv",
      label: "CV",
      color: undefined,
      scaleMax: 60,
      range: undefined,
      comparison: GoalComparison.AtMost,
      value: 36,
      progress: makeProgress({ value: 38, distance: 2, change: -1 }),
      steps: [],
    }),
    proposal(),
  ];
}

const cell = (name: string | RegExp) => page.getByRole("tab", { name });
/** The trajectory's plot, once the page has drawn it. */
async function chartSvg() {
  const chart = page.getByTestId("report-layered-chart");
  await expect.element(chart).toBeVisible();
  return chart.element();
}
const tabs = () => page.getByRole("tab").elements();
const attr = (svg: Element, id: string, name: string) =>
  Number(svg.querySelector(`[data-testid="${id}"]`)!.getAttribute(name));

beforeEach(async () => {
  await page.viewport(1280, 900);
  pageState.data = { user: { subjectId: VIEWER } };
  pageState.url = new URL("http://localhost/goals");
  pageState.shallow = null;
  goals.data = makeGoals(fourGoals());
  goals.error = undefined;
  trajectory.data = makeTrajectoryRun();
  trajectory.error = undefined;
  asked.requests.length = 0;
});

describe("the Goals page", () => {
  it("shows every goal in force in the strip, and no proposal, with the first selected", async () => {
    await render(GoalsPage);

    await expect.element(page.getByRole("heading", { name: "Goals", level: 1 })).toBeVisible();
    await expect.element(page.getByRole("tablist", { name: "Goals" })).toBeVisible();
    expect(tabs().map((tab) => tab.getAttribute("aria-selected"))).toEqual([
      "true",
      "false",
      "false",
    ]);
    expect(tabs().map((tab) => tab.getAttribute("tabindex"))).toEqual(["0", "-1", "-1"]);
    expect(tabs().some((tab) => tab.textContent?.includes("Time above range"))).toBe(false);
    await expect
      .element(page.getByRole("tabpanel"))
      .toHaveAttribute("aria-labelledby", `goal-tab-${TIR}`);
  });

  it.each([
    [4, [4]],
    [5, [3, 2]],
    [6, [3, 3]],
    [7, [4, 3]],
    [9, [3, 3, 3]],
    [10, [4, 3, 3]],
    [13, [4, 3, 3, 3]],
  ])("shares %i goals between rows on a wide page, each row filled", async (count, expected) => {
    goals.data = makeGoals(
      Array.from({ length: count }, (_, i) =>
        makeGoal({ id: `aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaa${10 + i}` })
      )
    );
    await render(GoalsPage);
    await expect.poll(() => tabs().length).toBe(count);

    const rows = Map.groupBy(tabs(), (tab) => Math.round(tab.getBoundingClientRect().top));
    expect([...rows.values()].map((row) => row.length)).toEqual(expected);
    const list = page.getByRole("tablist").element().getBoundingClientRect();
    for (const row of rows.values())
      expect(row.at(-1)!.getBoundingClientRect().right).toBeCloseTo(list.right, 0);
  });

  it("keeps one cell in each row, within the page, on a phone", async () => {
    await page.viewport(360, 780);
    await render(GoalsPage);
    await expect.poll(() => tabs().length).toBe(3);

    expect(new Set(tabs().map((tab) => tab.getBoundingClientRect().top)).size).toBe(3);
    expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(360);
  });

  it("states each goal's measure, figure, rule, distance and change as the API gives them", async () => {
    await render(GoalsPage);

    const tir = cell(/Time in consensus range, 70–180 mg\/dL/);
    await expect.element(tir).toMatchTextContent("54");
    await expect.element(tir).toMatchTextContent("At least 60%, last 14 days, by Mar 1, 2027");
    await expect
      .element(tir.getByTestId("goal-standing"))
      .toMatchTextContent(/^Not met, 6 points below · Up 4 points$/);
    // A screen reader gets the whole sentence, with the period the change compares with.
    await expect
      .element(tir)
      .toMatchTextContent("6 points below the goal. Up 4 points from the previous 14 days.");

    const tbr = cell(/Time below range, under 70 mg\/dL/);
    await expect.element(tbr).toMatchTextContent("2.8");
    await expect
      .element(tbr)
      .toMatchTextContent(
        `Reached ${formatMediumDate("2026-10-03T03:00:00Z")}. Met. Down 0.1 points from the previous 14 days.`
      );
  });

  it("shows a figure just short of its goal as it is, with the distance, and never as the goal", async () => {
    goals.data = makeGoals([
      makeGoal({ id: TIR, value: 70, progress: makeProgress({ value: 69.6, distance: -0.4 }) }),
    ]);
    await render(GoalsPage);

    const tir = cell(/Time in consensus range/);
    await expect.element(tir.getByTestId("goal-figure")).toMatchTextContent(/^69\.6$/);
    await expect.element(tir).toMatchTextContent("At least 70%");
    await expect.element(tir).toMatchTextContent("0.4 points below the goal.");
    await expect.element(tir.getByTestId("goal-pin")).toHaveAttribute("data-head", "hollow");
  });

  it("draws a filled pin head for a met goal and a hollow one for a goal not met", async () => {
    await render(GoalsPage);

    await expect
      .element(cell(/Time in consensus range/).getByTestId("goal-pin"))
      .toHaveAttribute("data-head", "hollow");
    await expect
      .element(cell(/Time below range/).getByTestId("goal-pin"))
      .toHaveAttribute("data-head", "filled");
  });

  it("places the pin and the fill along the fact's own scale, and colours only the fill", async () => {
    await render(GoalsPage);

    const pin = cell(/Time below range/).getByTestId("goal-pin");
    await expect.element(pin).toBeVisible();
    const box = pin.element().getBoundingClientRect();
    const fill = pin.getByTestId("goal-pin-fill").element();
    // 2.8 of a scale of 10.
    expect(fill.getBoundingClientRect().width / box.width).toBeCloseTo(0.28, 1);
    expect(getComputedStyle(fill).backgroundColor).not.toBe(
      getComputedStyle(cell(/^CV/).getByTestId("goal-pin-fill").element()).backgroundColor
    );
  });

  it("uses no outcome colour: a met and a missed goal's text and marks have the same ink", async () => {
    await render(GoalsPage);

    await expect.element(cell(/Time below range/)).toBeVisible();
    const ink = (name: RegExp) =>
      getComputedStyle(cell(name).getByTestId("goal-standing").element()).color;
    expect(ink(/Time below range/)).toBe(ink(/Time in consensus range/));
  });

  it("selects a goal on click, and shows its record and asks for its trajectory", async () => {
    await render(GoalsPage);

    await cell(/Time below range/).click();

    await expect.element(cell(/Time below range/)).toHaveAttribute("aria-selected", "true");
    await expect
      .element(page.getByRole("tabpanel"))
      .toHaveAttribute("aria-labelledby", `goal-tab-${TBR}`);
    await expect
      .element(page.getByRole("heading", { name: "Time below range, under 70 mg/dL" }))
      .toBeVisible();
    await expect
      .element(page.getByTestId("goal-trajectory-card"))
      .toMatchTextContent("Last 14 days, each week");
    const record = page.getByTestId("goal-record");
    await expect.element(record).toMatchTextContent("Reached a goal: At most 4%.");
    await expect.element(record).toMatchTextContent("You set a goal: At most 4%.");
    expect(asked.requests.at(-1)).toMatchObject({ goalId: TBR, field: "timeBelow", days: 14 });
  });

  it("fades the old goal out in the place where the new one fades in", async () => {
    await render(GoalsPage);
    const cards = () => page.getByTestId("goal-trajectory-card").elements();
    await expect.poll(() => cards().length).toBe(1);

    cell(/Time below range/)
      .element()
      .dispatchEvent(new MouseEvent("click", { bubbles: true }));

    await expect.poll(() => cards().length, { interval: 5 }).toBe(2);
    const [old, next] = cards();
    expect(next.getBoundingClientRect().top).toBe(old.getBoundingClientRect().top);
    expect(next.getBoundingClientRect().left).toBe(old.getBoundingClientRect().left);
    expect(old.textContent).toContain("Time in consensus range");
    expect(next.textContent).toContain("Time below range");
    expect(old.closest("[inert]")).not.toBeNull();
    await expect.poll(() => cards().length).toBe(1);
  });

  it("names a goal over one day as the last 24 hours over the trajectory", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, days: 1 })]);
    await render(GoalsPage);

    await expect
      .element(page.getByTestId("goal-trajectory-card"))
      .toMatchTextContent("Last 24 hours, each week");
  });

  it("opens on the goal the address names, and puts a goal the reader selects in the address", async () => {
    livePage(`http://localhost/goals?goal=${CV}`);
    await render(GoalsPage);

    await expect.element(cell(/^CV/)).toHaveAttribute("aria-selected", "true");
    await expect.poll(() => asked.requests.at(-1)?.goalId).toBe(CV);

    await cell(/Time below range/).click();
    await expect.element(cell(/Time below range/)).toHaveAttribute("aria-selected", "true");
    await expect.poll(() => shownAddress().searchParams.get("goal")).toBe(TBR);

    reloadPageData();
    await tick();
    await expect.element(cell(/Time below range/)).toHaveAttribute("aria-selected", "true");
  });

  it("opens on the first goal when the address names a goal that is not in force", async () => {
    pageState.url = new URL("http://localhost/goals?goal=ffffffff-ffff-4fff-8fff-ffffffffffff");
    await render(GoalsPage);

    await expect.element(cell(/Time in consensus range/)).toHaveAttribute("aria-selected", "true");
  });

  it("asks for the trajectory from the start of the goal's first step", async () => {
    await render(GoalsPage);

    await expect.element(page.getByTestId("goal-trajectory")).toBeVisible();
    expect(asked.requests[0]).toEqual({
      goalId: TIR,
      dataset: "glucose_statistics",
      field: "timeInRangePercent",
      days: 14,
      since: Date.parse("2026-08-10T09:00:00Z"),
    });
  });

  it("names the reader as You and another member by name in the record, newest first", async () => {
    await render(GoalsPage);

    const entries = page.getByTestId("goal-record").getByRole("listitem");
    await expect
      .element(entries.first())
      .toMatchTextContent("You agreed to a goal: At least 60% by Mar 1, 2027.");
    await expect
      .element(entries.last())
      .toMatchTextContent("Dr. Lena Ortiz proposed a goal: At least 60% by Mar 1, 2027.");
  });

  it("shows the record of each goal the selected goal follows under its own, newest first", async () => {
    const first = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    goals.data = makeGoals([
      makeGoal({
        id: first,
        value: 50,
        state: GoalState.Reached,
        endedAt: "2026-11-14T09:00:00Z",
        progress: undefined,
        steps: [],
        record: [
          {
            kind: GoalEventKind.Replaced,
            subjectId: VIEWER,
            name: "Sam Reader",
            at: "2026-11-14T09:00:00Z",
          },
          { kind: GoalEventKind.Reached, at: "2026-11-12T03:00:00Z" },
          {
            kind: GoalEventKind.Set,
            subjectId: VIEWER,
            name: "Sam Reader",
            at: "2026-08-10T09:00:00Z",
          },
        ],
      }),
      makeGoal({ id: TIR }),
    ]);
    await render(GoalsPage);

    const lines = () =>
      page
        .getByTestId("goal-record")
        .getByRole("listitem")
        .elements()
        .map((li) => li.querySelector("span")?.textContent);
    await expect
      .poll(lines)
      .toEqual([
        "You agreed to a goal: At least 60%.",
        "Dr. Lena Ortiz proposed a goal: At least 60%.",
        "You set a next step after a goal: At least 50%.",
        "Reached a goal: At least 50%.",
        "You set a goal: At least 50%.",
      ]);
  });

  it("keys the filled mark only for a goal with a reached step", async () => {
    await render(GoalsPage);

    const key = page.getByTestId("goal-trajectory-key");
    await expect.element(key).toMatchTextContent("Measured");
    await expect.element(key).toMatchTextContent("Goal");
    await expect.element(key).toMatchTextContent("Step reached");

    await cell(/^CV/).click();
    await expect.element(page.getByRole("heading", { name: "CV", exact: true })).toBeVisible();
    // The old goal's card is on the page until it has faded out.
    await expect.poll(() => key.elements().length).toBe(1);
    expect(key.element().textContent).not.toContain("Step reached");
  });

  it("gives each tab one name: the pin inside a cell is hidden from a screen reader", async () => {
    await render(GoalsPage);

    const pin = cell(/Time in consensus range/).getByTestId("goal-pin");
    await expect.element(pin).toHaveAttribute("aria-hidden", "true");
    expect(pin.element().hasAttribute("aria-label")).toBe(false);
    expect(page.getByRole("tablist").getByRole("img").elements()).toHaveLength(0);
    // Inside a button only phrasing content is valid.
    expect(tabs()[0].querySelector("div")).toBeNull();
  });
});

describe("the Goals page's proposals", () => {
  it("shows a proposal above the strip as one line: who proposed it, the goal and when, and that it waits", async () => {
    await render(GoalsPage);

    const line = page.getByTestId("goal-proposal");
    await expect.element(line).toMatchTextContent("Waiting for an owner of this site to answer");
    await expect
      .element(line)
      .toMatchTextContent(
        `Dr. Lena Ortiz proposed a goal for Time above range, over 180 mg/dL. Goal: At most 30% by Apr 1, 2027, for the last 14 days. Proposed ${formatMediumDate("2026-11-27T09:00:00Z")}.`
      );
    const above = line.element().compareDocumentPosition(page.getByRole("tablist").element());
    expect(above & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("is read-only for a reader who cannot write goals: no button answers a proposal", async () => {
    goals.data = makeGoals(fourGoals());
    await render(GoalsPage);

    await expect.element(page.getByTestId("goal-proposal")).toBeVisible();
    expect(
      page.getByRole("button", { name: /add|propose|accept|decline/i }).elements()
    ).toHaveLength(0);
    expect(page.getByTestId("goal-proposals").getByRole("button").elements()).toHaveLength(0);
  });

  it("shows every proposal, and none of them is a tab or has a trajectory", async () => {
    goals.data = makeGoals([proposal(), { ...proposal(), id: CV, value: 20 }]);
    await render(GoalsPage);

    await expect.poll(() => page.getByTestId("goal-proposal").elements().length).toBe(2);
    expect(tabs()).toHaveLength(0);
    expect(asked.requests).toHaveLength(0);
    await expect
      .element(page.getByTestId("goals-empty").getByRole("heading", { name: "No goals in force" }))
      .toBeVisible();
  });

  it("shows no list of proposals when there is none", async () => {
    goals.data = makeGoals(fourGoals().slice(0, 3));
    await render(GoalsPage);

    await expect.element(cell(/Time in consensus range/)).toBeVisible();
    expect(page.getByTestId("goal-proposals").elements()).toHaveLength(0);
  });
});

describe("the Goals page's strip from the keyboard", () => {
  async function focusFirst() {
    await render(GoalsPage);
    await expect.element(cell(/Time in consensus range/)).toBeVisible();
    (tabs()[0] as HTMLElement).focus();
    asked.requests.length = 0;
  }
  const selected = () => tabs().findIndex((tab) => tab.getAttribute("aria-selected") === "true");
  const focused = () => tabs().findIndex((tab) => tab === document.activeElement);

  it("moves focus, and not the selection, with the arrow keys, so no report runs for a cell passed over", async () => {
    await focusFirst();

    await userEvent.keyboard("{ArrowRight}");
    await expect.poll(focused).toBe(1);
    await userEvent.keyboard("{ArrowRight}");
    await expect.poll(focused).toBe(2);
    await userEvent.keyboard("{ArrowLeft}");
    await expect.poll(focused).toBe(1);

    expect(selected()).toBe(0);
    expect(asked.requests).toHaveLength(0);
    await expect
      .element(page.getByRole("tabpanel"))
      .toHaveAttribute("aria-labelledby", `goal-tab-${TIR}`);
  });

  it("selects the focused goal with Enter, and with Space", async () => {
    await focusFirst();

    await userEvent.keyboard("{ArrowRight}{Enter}");
    await expect.poll(selected).toBe(1);
    await expect
      .element(page.getByRole("tabpanel"))
      .toHaveAttribute("aria-labelledby", `goal-tab-${TBR}`);
    expect(asked.requests.at(-1)).toMatchObject({ goalId: TBR });
    expect(focused()).toBe(1);

    await userEvent.keyboard("{ArrowRight} ");
    await expect.poll(selected).toBe(2);
    await expect
      .element(page.getByRole("tabpanel"))
      .toHaveAttribute("aria-labelledby", `goal-tab-${CV}`);
  });

  it("wraps focus from the first goal to the last and back", async () => {
    await focusFirst();

    await userEvent.keyboard("{ArrowLeft}");
    await expect.poll(focused).toBe(2);
    await userEvent.keyboard("{ArrowRight}");
    await expect.poll(focused).toBe(0);
  });

  it("goes to the last goal with End and the first with Home", async () => {
    await focusFirst();

    await userEvent.keyboard("{End}");
    await expect.poll(focused).toBe(2);
    await userEvent.keyboard("{Home}");
    await expect.poll(focused).toBe(0);
    expect(selected()).toBe(0);
  });

  it("keeps only the selected goal in the tab order", async () => {
    await focusFirst();

    await userEvent.keyboard("{End}{Enter}");
    await expect.poll(selected).toBe(2);
    expect(tabs().map((tab) => tab.getAttribute("tabindex"))).toEqual(["-1", "-1", "0"]);
  });

  it("marks the selected cell with a 3 px rule at its top", async () => {
    await focusFirst();

    const top = (index: number) => getComputedStyle(tabs()[index]);
    expect(top(0).borderTopWidth).toBe("3px");
    expect(top(0).borderTopColor).not.toBe(top(1).borderTopColor);
    // Every cell keeps the rule's room, so selecting one moves nothing.
    expect(top(1).borderTopWidth).toBe("3px");
    expect(tabs()[0].getBoundingClientRect().height).toBe(tabs()[1].getBoundingClientRect().height);
  });
});

describe("the Goals page's trajectory", () => {
  it("draws the measure as a line and the goal as dashed steps on one chart, with the reached step marked and dated", async () => {
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    expect(svg.querySelectorAll('[data-testid="report-layer-line"]').length).toBe(1);
    expect(svg.querySelectorAll('[data-testid="report-layer-reached"]').length).toBe(1);
    expect(svg.querySelector('[data-testid="report-layer-reached-date"]')!.textContent).toBe(
      "Reached Nov 12"
    );
  });

  it("marks the end of the measured line at today with its value, in the line's colour and under the goal it is short of", async () => {
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-line-end-value"]')?.textContent)
      .toBe("54%");
    const end = svg.querySelector('[data-testid="report-line-end"]')!;
    expect(attr(svg, "report-line-end", "cx")).toBeCloseTo(
      attr(svg, "report-horizon-now", "x1"),
      3
    );
    expect(end.getAttribute("fill")).toBe("var(--glucose-in-range)");
    expect(attr(svg, "report-line-end-value", "y")).toBeGreaterThan(
      attr(svg, "report-line-end", "cy")
    );
  });

  it("puts the value over the end of a line that is past the goal", async () => {
    trajectory.data = makeTrajectoryRun({ measured: [50, 66] });
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-line-end-value"]')?.textContent)
      .toBe("66%");
    expect(attr(svg, "report-line-end-value", "y")).toBeLessThan(
      attr(svg, "report-line-end", "cy")
    );
  });

  it.each([
    ["hollow", makeProgress()],
    ["filled", makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64, distance: 4 })],
    ["dashed", makeProgress({ outcome: GoalOutcome.TooLittleData })],
  ])(
    "puts the strip's %s pin where the step in force meets the due date",
    async (head, progress) => {
      goals.data = makeGoals([makeGoal({ id: TIR, dueOn: "2027-03-01", progress })]);
      await render(GoalsPage);

      const svg = await chartSvg();
      await expect
        .poll(() =>
          svg.querySelector('[data-testid="report-horizon-pin"]')?.getAttribute("data-head")
        )
        .toBe(head);
      await expect.element(page.getByTestId("goal-pin").first()).toHaveAttribute("data-head", head);
      const step = [...svg.querySelectorAll('[data-testid="report-layer-step"]')].at(-1)!;
      expect(attr(svg, "report-horizon-pin", "cy")).toBe(Number(step.getAttribute("y1")));
      expect(attr(svg, "report-horizon-pin", "cx")).toBe(attr(svg, "report-horizon-mark", "x1"));
    }
  );

  it("puts no pin on the chart of a goal with no due date, or one past the end of the axis", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: "2028-11-29" })]);
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark-label"]'))
      .not.toBeNull();
    expect(svg.querySelector('[data-testid="report-horizon-pin"]')).toBeNull();

    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: undefined })]);
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark-label"]'))
      .toBeNull();
    expect(svg.querySelector('[data-testid="report-horizon-pin"]')).toBeNull();
  });

  it("draws the goal's steps in the chart's own ink, as the pin, and the measure in its fact's colour, with no key", async () => {
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    expect(svg.querySelector('[data-testid="report-layer-line"]')!.getAttribute("stroke")).toBe(
      "var(--glucose-in-range)"
    );
    expect(svg.querySelector('[data-testid="report-layer-step"]')!.getAttribute("stroke")).toBe(
      "var(--foreground)"
    );
    expect(svg.querySelector('[data-testid="report-layer-reached"]')!.getAttribute("fill")).toBe(
      "var(--foreground)"
    );
    expect(page.getByTestId("report-legend").elements()).toHaveLength(0);
  });

  it("draws the line of a fact with no colour in muted ink, so it is not the ink of the goal's steps", async () => {
    // As the API runs a goal of CV: neither its line nor its steps have a colour.
    const run = makeTrajectoryRun();
    for (const layer of run.result.panels[0].tracks[0].layers)
      for (const field of layer.fields) delete field.color;
    trajectory.data = run;
    goals.data = makeGoals([makeGoal({ id: CV, label: "CV", color: undefined, range: undefined })]);
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    const line = svg.querySelector('[data-testid="report-layer-line"]')!;
    const step = svg.querySelector('[data-testid="report-layer-step"]')!;
    expect(line.getAttribute("stroke")).toBe("var(--muted-foreground)");
    expect(step.getAttribute("stroke")).toBe("var(--foreground)");
    expect(getComputedStyle(line).stroke).not.toBe(getComputedStyle(step).stroke);
    expect(step.getAttribute("stroke-dasharray")).toBe("6 4");
    expect(line.getAttribute("stroke-dasharray")).toBeNull();
  });

  it("marks today, shades the time after it, and names the due date at the start of that day in the person's zone", async () => {
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-now-label"]')?.textContent)
      .toBe("Today");
    expect(attr(svg, "report-horizon", "width")).toBeGreaterThan(0);
    expect(svg.querySelector('[data-testid="report-horizon-mark-label"]')!.textContent).toBe(
      "Due Mar 1, 2027"
    );
    // The run is 100 days to noon UTC on 29 Nov; 1 Mar at midnight UTC is 91.5 days later.
    const nowX = attr(svg, "report-horizon-now", "x1");
    expect((attr(svg, "report-horizon-mark", "x1") - nowX) / nowX).toBeCloseTo(91.5 / 100, 2);
  });

  it("puts the due date's rule at midnight in the person's zone, not at midnight UTC", async () => {
    // Midnight on 1 Mar in Auckland (UTC+13 then) is 11:00 UTC on 28 Feb: 90.96 days after the run's end.
    trajectory.data = makeTrajectoryRun({ timeZone: "Pacific/Auckland" });
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark"]'))
      .not.toBeNull();
    const nowX = attr(svg, "report-horizon-now", "x1");
    const ahead = (Date.UTC(2027, 1, 28, 11) - NOW) / DAY_MS;
    expect((attr(svg, "report-horizon-mark", "x1") - nowX) / nowX).toBeCloseTo(ahead / 100, 3);
    expect(svg.querySelector('[data-testid="report-horizon-mark-label"]')!.textContent).toBe(
      "Due Mar 1, 2027"
    );
  });

  it("shows four weeks after today, and names no due date, for a goal without one", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: undefined })]);
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect.poll(() => svg.querySelector('[data-testid="report-horizon-now"]')).not.toBeNull();
    expect(svg.querySelector('[data-testid="report-horizon-mark-label"]')).toBeNull();
    expect(
      attr(svg, "report-horizon", "width") / attr(svg, "report-horizon-now", "x1")
    ).toBeCloseTo(28 / 100, 1);
  });

  it("shows no more time after today than before it for a due date two years ahead, and names it at the right edge with no rule", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: "2028-11-29" })]);
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark-label"]')?.textContent)
      .toBe("Due Nov 29, 2028");
    expect(svg.querySelector('[data-testid="report-horizon-mark"]')).toBeNull();
    const nowX = attr(svg, "report-horizon-now", "x1");
    const shaded = attr(svg, "report-horizon", "width");
    // The run is 100 days long, so the axis shows 100 days after today: the measured part is half of it.
    expect(shaded / nowX).toBeCloseTo(1, 1);
    const label = svg.querySelector('[data-testid="report-horizon-mark-label"]')!;
    expect(label.getAttribute("text-anchor")).toBe("end");
    expect(Number(label.getAttribute("x"))).toBeCloseTo(nowX + shaded, 0);
  });

  it("marks a due date that has passed, and the cell of a goal the API says is overdue says it is due and not met", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: "2026-11-01", overdue: true })]);
    await render(GoalsPage);

    const svg = await chartSvg();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark-label"]')?.textContent)
      .toBe("Due Nov 1, 2026");
    const nowX = attr(svg, "report-horizon-now", "x1");
    // 1 Nov at midnight UTC is 28.5 days before the run's end.
    expect((nowX - attr(svg, "report-horizon-mark", "x1")) / nowX).toBeCloseTo(28.5 / 100, 2);
    await expect
      .element(cell(/Time in consensus range/))
      .toMatchTextContent("Due Nov 1, 2026. Not met. 6 points below the goal.");
    await expect
      .element(cell(/Time in consensus range/).getByTestId("goal-standing"))
      .toMatchTextContent(/^Overdue · Not met, 6 points below · Up 4 points$/);
  });

  it("says a met goal the API says is overdue is due and met", async () => {
    const met = makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64, distance: 4 });
    goals.data = makeGoals([
      makeGoal({ id: TIR, dueOn: "2026-11-01", overdue: true, progress: met }),
    ]);
    await render(GoalsPage);

    await expect
      .element(cell(/Time in consensus range/))
      .toMatchTextContent("Due Nov 1, 2026. Met.");
  });

  it("does not decide overdue itself: a goal with a due date long past says nothing of it unless the API does", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, dueOn: "2020-01-01", overdue: false })]);
    await render(GoalsPage);

    const standing = cell(/Time in consensus range/).getByTestId("goal-standing");
    await expect.element(standing).toMatchTextContent(/^Not met, 6 points below · Up 4 points$/);
    expect(cell(/Time in consensus range/).element().textContent).not.toMatch(/Due|Overdue/);
  });

  it("writes a glucose goal in the reader's unit the same in the cell, the record and the past goals", async () => {
    // A goal set at 8.5 mmol/L, stored as 153.1547 mg/dL.
    const mean = {
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      color: undefined,
      scaleMax: 250,
      range: undefined,
      comparison: GoalComparison.AtMost,
      value: 153.1547,
    };
    goals.data = makeGoals([
      makeGoal({
        id: TIR,
        ...mean,
        progress: makeProgress({ value: 171, distance: 17.8453, change: 0.3 }),
      }),
      makeGoal({
        id: CV,
        ...mean,
        state: GoalState.Retired,
        endedAt: "2026-09-02T09:00:00Z",
        progress: undefined,
      }),
    ]);
    await render(GoalsPage);

    const only = cell(/Mean glucose/);
    await expect.element(only.getByTestId("goal-figure")).toMatchTextContent(/^171$/);
    await expect.element(only).toMatchTextContent("At most 153 mg/dL");
    await expect
      .element(only)
      .toMatchTextContent(
        "18 mg/dL above the goal. Up less than 1 mg/dL from the previous 14 days."
      );
    await expect.element(page.getByTestId("goal-record")).toMatchTextContent("At most 153 mg/dL.");
    await page.getByRole("button", { name: "Past goals (1)" }).click();
    await expect.element(page.getByTestId("past-goals")).toMatchTextContent("At most 153 mg/dL.");
    expect(page.getByTestId("goals-page").element().textContent).not.toContain("153.1");
  });

  it("draws the plot at its box's size once the browser has one, with nothing left of the server's size", async () => {
    await render(GoalsPage);

    const chart = page.getByTestId("report-layered-chart");
    await expect.element(chart).toBeVisible();
    await expect.poll(() => chart.element().hasAttribute("data-server-size")).toBe(false);
    expect(chart.element().className).not.toContain("invisible");
    const width = Number(chart.element().querySelector("svg")!.getAttribute("width"));
    expect(width).toBeCloseTo(chart.element().getBoundingClientRect().width, 0);
  });

  it("states the API's reasons when the spec cannot run", async () => {
    trajectory.data = {
      errors: [{ path: "panels[0]", message: "Goals covers at most 183 days." }],
      spec: { version: 1 },
    };
    await render(GoalsPage);

    await expect.element(page.getByText("Goals covers at most 183 days.")).toBeVisible();
  });

  it("states that the chart could not be read when the run fails, and keeps the strip and the record", async () => {
    trajectory.data = undefined;
    trajectory.error = new Error("socket closed");
    await render(GoalsPage);

    await expect.element(page.getByTestId("goal-trajectory").getByRole("alert")).toBeVisible();
    expect(tabs()).toHaveLength(3);
    await expect.element(page.getByTestId("goal-record")).toBeVisible();
    expect(page.getByTestId("goals-error").elements()).toHaveLength(0);
  });

  it("states a result it cannot read", async () => {
    trajectory.data = { errors: [], result: { panels: "none" } };
    await render(GoalsPage);

    await expect
      .element(page.getByText("The report data has a form that this page cannot show."))
      .toBeVisible();
  });
});

describe("the Goals page's states", () => {
  it("shows a dashed card with no button when there are no goals", async () => {
    goals.data = makeGoals([]);
    await render(GoalsPage);

    const empty = page.getByTestId("goals-empty");
    await expect.element(empty.getByRole("heading", { name: "No goals" })).toBeVisible();
    expect(getComputedStyle(empty.element()).borderStyle).toBe("dashed");
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByRole("tablist").elements()).toHaveLength(0);
  });

  it("states too little data with its coverage, hatches the fill and claims no met state", async () => {
    goals.data = makeGoals([
      makeGoal({
        id: TIR,
        progress: makeProgress({
          outcome: GoalOutcome.TooLittleData,
          met: true,
          value: 71,
          coverage: 41,
        }),
      }),
    ]);
    await render(GoalsPage);

    const tir = cell(/Time in consensus range/);
    await expect
      .element(tir)
      .toMatchTextContent("Too little data. The sensor data covers 41% of the last 14 days.");
    await expect.element(tir.getByTestId("goal-pin")).toHaveAttribute("data-head", "dashed");
    expect(getComputedStyle(tir.getByTestId("goal-pin-fill").element()).backgroundImage).not.toBe(
      "none"
    );
    expect(tir.element().textContent).not.toMatch(/Met/);
  });

  it("gives a reader limited to 24 hours the goal and the reason, with no figure, no chart and no reached entry", async () => {
    // As the API answers such a reader: no progress, no reached date on the goal or on a step, and an earlier step
    // that a next step replaced is "replaced", since which it was is a judgement of the fact.
    const limited = makeGoal({
      id: TIR,
      progress: undefined,
      reachedAt: undefined,
      uncheckable: GoalUncheckableReason.HistoryLimited,
    });
    limited.steps = limited.steps.map((step) => ({
      ...step,
      reachedAt: undefined,
      state: step.state === GoalState.Reached ? GoalState.Replaced : step.state,
    }));
    goals.data = makeGoals([limited]);
    await render(GoalsPage);

    const tir = cell(/Time in consensus range/);
    await expect
      .element(tir)
      .toMatchTextContent("24 hours only. Progress over a period is not available.");
    await expect.element(tir).toMatchTextContent("At least 60%");
    expect(tir.getByTestId("goal-figure").elements()).toHaveLength(0);
    expect(tir.getByTestId("goal-pin-fill").elements()).toHaveLength(0);
    await expect
      .element(page.getByTestId("goal-unchecked"))
      .toMatchTextContent("24 hours only. Progress over a period is not available.");
    expect(page.getByTestId("goal-trajectory").elements()).toHaveLength(0);
    expect(asked.requests).toHaveLength(0);
    await expect.element(page.getByTestId("goal-record")).toBeVisible();
    expect(page.getByTestId("goals-page").element().textContent).not.toMatch(/Reached|reached/);
  });

  it("draws a bare bar, with no pin, for a goal whose fact Nocturne no longer has", async () => {
    goals.data = makeGoals([
      makeGoal({
        id: TIR,
        label: "oldFigure",
        color: undefined,
        scaleMax: undefined,
        range: undefined,
        progress: undefined,
        uncheckable: GoalUncheckableReason.UnknownFact,
      }),
    ]);
    await render(GoalsPage);

    const only = cell(/oldFigure/);
    await expect
      .element(only)
      .toMatchTextContent("Nocturne cannot measure this goal. Progress is not available.");
    expect(only.getByTestId("goal-pin-mark").elements()).toHaveLength(0);
    expect(only.getByTestId("goal-pin-fill").elements()).toHaveLength(0);
  });

  it("names the access a reader lacks for a goal's fact", async () => {
    goals.data = makeGoals([
      makeGoal({
        id: TIR,
        progress: undefined,
        uncheckable: GoalUncheckableReason.MissingScope,
        missingScope: "glucose.read",
      }),
    ]);
    await render(GoalsPage);

    const reason =
      'Your access does not include "View glucose readings". Progress is not available.';
    await expect.element(cell(/Time in consensus range/)).toMatchTextContent(reason);
    await expect.element(page.getByTestId("goal-unchecked")).toMatchTextContent(reason);
    expect(asked.requests).toHaveLength(0);
  });

  it("states that there is nothing to compare, and no change, when the previous period had too little data", async () => {
    goals.data = makeGoals([
      makeGoal({
        id: TIR,
        progress: makeProgress({
          change: undefined,
          previousValue: undefined,
          previousOutcome: GoalOutcome.TooLittleData,
          previousCoverage: 22,
        }),
      }),
    ]);
    await render(GoalsPage);

    const tir = cell(/Time in consensus range/);
    await expect
      .element(tir)
      .toMatchTextContent(
        "6 points below the goal. The previous 14 days had too little data to compare."
      );
    expect(tir.element().textContent).not.toMatch(/\b(Up|Down|No change)\b/);
  });

  it("shows the page's error state, and no strip, when the goals cannot be read", async () => {
    goals.data = undefined;
    goals.error = new Error("socket closed");
    await render(GoalsPage);

    await expect.element(page.getByTestId("goals-error")).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Goals", level: 1 })).toBeVisible();
    expect(page.getByRole("tablist").elements()).toHaveLength(0);
    expect(page.getByTestId("goals-empty").elements()).toHaveLength(0);
  });

  it("shows no strip and no empty card while the goals are read", async () => {
    goals.data = undefined;
    await render(GoalsPage);

    await expect.element(page.getByRole("heading", { name: "Goals", level: 1 })).toBeVisible();
    expect(page.getByRole("tablist").elements()).toHaveLength(0);
    expect(page.getByTestId("goals-empty").elements()).toHaveLength(0);
  });
});

describe("the Goals page's past goals", () => {
  const past = () => [
    makeGoal({ id: TIR }),
    makeGoal({
      id: TBR,
      value: 50,
      state: GoalState.Reached,
      endedAt: "2026-11-14T09:00:00Z",
      progress: undefined,
    }),
    makeGoal({
      id: CV,
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      range: undefined,
      comparison: GoalComparison.AtMost,
      value: 170,
      state: GoalState.Retired,
      endedAt: "2026-09-02T09:00:00Z",
      progress: undefined,
    }),
    makeGoal({
      id: TAR,
      value: 65,
      state: GoalState.Declined,
      endedAt: "2026-07-01T09:00:00Z",
      progress: undefined,
      record: [
        {
          kind: GoalEventKind.Declined,
          subjectId: VIEWER,
          name: "Sam Reader",
          at: "2026-07-01T09:00:00Z",
        },
        {
          kind: GoalEventKind.Proposed,
          subjectId: CLINICIAN,
          name: "Dr. Lena Ortiz",
          at: "2026-06-28T09:00:00Z",
        },
      ],
    }),
  ];

  it("keeps goals no longer in force out of the strip and counts them, with declined proposals, on the button", async () => {
    goals.data = makeGoals(past());
    await render(GoalsPage);

    await expect.element(page.getByRole("button", { name: "Past goals (3)" })).toBeVisible();
    expect(tabs()).toHaveLength(1);
  });

  it("lists each goal that ended with its rule and how it ended, in a side sheet", async () => {
    goals.data = makeGoals(past());
    await render(GoalsPage);

    await page.getByRole("button", { name: "Past goals (3)" }).click();

    const sheet = page.getByRole("dialog", { name: "Past goals" });
    await expect.element(sheet).toBeVisible();
    await expect
      .element(sheet)
      .toMatchTextContent("Goals that ended, and proposals that were declined.");
    const items = sheet.getByTestId("past-goals").getByRole("listitem");
    expect(items.elements()).toHaveLength(2);
    await expect
      .element(items.nth(0))
      .toMatchTextContent(
        `At least 50%. Reached and replaced ${formatMediumDate("2026-11-14T09:00:00Z")}.`
      );
    await expect.element(items.nth(1)).toMatchTextContent("Mean glucose");
    await expect
      .element(items.nth(1))
      .toMatchTextContent(
        `At most 170 mg/dL. Retired ${formatMediumDate("2026-09-02T09:00:00Z")}.`
      );
  });

  it("lists a declined proposal under its own heading, with who declined it and when", async () => {
    goals.data = makeGoals(past());
    await render(GoalsPage);

    await page.getByRole("button", { name: "Past goals (3)" }).click();

    const sheet = page.getByRole("dialog", { name: "Past goals" });
    await expect.element(sheet.getByRole("heading", { name: "Declined proposals" })).toBeVisible();
    const declined = sheet.getByTestId("declined-proposals").getByRole("listitem");
    expect(declined.elements()).toHaveLength(1);
    await expect
      .element(declined.first())
      .toMatchTextContent(
        `At least 65%. You declined it ${formatMediumDate("2026-07-01T09:00:00Z")}.`
      );
    expect(sheet.getByTestId("past-goals").element().textContent).not.toContain("65%");
  });

  it("shows only the declined proposals where no goal ended, and no such heading where none was declined", async () => {
    goals.data = makeGoals([past()[0], past()[3]]);
    const view = await render(GoalsPage);
    await page.getByRole("button", { name: "Past goals (1)" }).click();
    const sheet = page.getByRole("dialog", { name: "Past goals" });
    await expect.element(sheet.getByTestId("declined-proposals")).toBeVisible();
    expect(sheet.getByTestId("past-goals").elements()).toHaveLength(0);
    view.unmount();

    goals.data = makeGoals(past().slice(0, 3));
    await render(GoalsPage);
    await page.getByRole("button", { name: "Past goals (2)" }).click();
    await expect
      .element(page.getByRole("dialog", { name: "Past goals" }).getByTestId("past-goals"))
      .toBeVisible();
    expect(page.getByRole("heading", { name: "Declined proposals" }).elements()).toHaveLength(0);
  });

  it("shows no button when no goal is past", async () => {
    await render(GoalsPage);

    await expect.element(cell(/Time in consensus range/)).toBeVisible();
    expect(page.getByRole("button", { name: /Past goals/ }).elements()).toHaveLength(0);
  });

  it("shows the past goals beside the empty card when no goal is in force", async () => {
    goals.data = makeGoals(past().slice(1));
    await render(GoalsPage);

    await expect
      .element(page.getByTestId("goals-empty").getByRole("heading", { name: "No goals" }))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Past goals (3)" })).toBeVisible();
  });
});
