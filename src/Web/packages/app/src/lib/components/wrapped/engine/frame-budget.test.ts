import { describe, expect, it } from "vitest";
import { FrameBudget, OVER_BUDGET_FOR_MS } from "./frame-budget.js";

/** Frames `gap` ms apart from `start` for `ms`; whether the budget tripped, and the time it got to. */
function run(budget: FrameBudget, start: number, gap: number, ms: number) {
  let now = start;
  let tripped = false;
  while (now < start + ms) {
    now += gap;
    tripped = budget.frame(now);
  }
  return { tripped, now };
}

describe("the frame budget", () => {
  it("leaves a page at 60 fps as it is", () => {
    expect(run(new FrameBudget(), 0, 1000 / 60, 5000).tripped).toBe(false);
  });

  it("lets a short run of slow frames go", () => {
    const budget = new FrameBudget();
    const { now } = run(budget, 0, 40, OVER_BUDGET_FOR_MS / 2);
    expect(run(budget, now, 1000 / 60, 3000).tripped).toBe(false);
  });

  it("trips once the frames stay slow, and stays tripped", () => {
    const budget = new FrameBudget();
    const { tripped, now } = run(budget, 0, 40, OVER_BUDGET_FOR_MS * 2);
    expect(tripped).toBe(true);
    expect(run(budget, now, 1000 / 60, 3000).tripped).toBe(true);
  });

  it("does not count a hidden tab's gap as a slow frame", () => {
    const budget = new FrameBudget();
    let now = run(budget, 0, 1000 / 60, 1000).now;
    for (let i = 0; i < 10; i++) {
      now += 5000;
      expect(budget.frame(now)).toBe(false);
    }
  });
});
