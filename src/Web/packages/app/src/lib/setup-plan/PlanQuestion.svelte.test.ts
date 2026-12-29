import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { collapsed } from "#lib/test-utils/words.js";
import { guidePlan } from "./guide-plan.svelte.js";
import { readPlan, writePlan } from "./plan-storage.js";
import PlanQuestion from "./PlanQuestion.svelte";

const question = () => page.getByTestId("plan-question");
const listed = (title: string) =>
  [...question().getByText(title).element().parentElement!.querySelectorAll("li")].map((item) =>
    collapsed(item.textContent)
  );
const inUse = () => page.getByTestId("plan-in-use");

beforeEach(() => writePlan({ ids: ["dexcom", "nightscout", "discord", "clock"], accepted: false }));
afterEach(() => {
  writePlan(null);
  guidePlan.restore();
  vi.restoreAllMocks();
});

describe("PlanQuestion", () => {
  it("asks the owner, names what it marks and what has no step, and uses nothing before the yes", async () => {
    const request = vi.spyOn(window, "fetch");
    await render(PlanQuestion, { stage: "core", owner: true });

    await expect
      .element(question().getByRole("heading", { name: "Use the plan from your link?" }))
      .toBeVisible();
    expect(listed("Nocturne marks these in the setup")).toEqual([
      "Dexcom",
      "Nightscout",
      "Discord",
    ]);
    expect(listed("This setup has no step for these")).toEqual(["A clock"]);
    expect(guidePlan.accepted.size).toBe(0);
    expect(readPlan()?.accepted).toBe(false);
    expect(request).not.toHaveBeenCalled();
  });

  it("puts the move from Nightscout with what has no step once the first run is over", async () => {
    await render(PlanQuestion, { stage: "hub", owner: true });

    await expect.element(question()).toBeVisible();
    expect(listed("This setup has no step for these")).toEqual(["Nightscout", "A clock"]);
  });

  it.each([
    ["waits for an answer", false],
    ["is in use", true],
  ])("shows nothing to a person who does not own the site when a plan %s", async (_, accepted) => {
    writePlan({ ids: ["dexcom"], accepted });
    const { container } = await render(PlanQuestion, { stage: "core", owner: false });

    expect(container.textContent?.trim()).toBe("");
  });

  it("uses the plan after the yes, without a request, and puts the focus on what it did", async () => {
    const request = vi.spyOn(window, "fetch");
    const onAccept = vi.fn(() => expect(guidePlan.accepted.has("dexcom")).toBe(true));
    await render(PlanQuestion, { stage: "core", owner: true, onAccept });

    await page.getByRole("button", { name: "Use this plan" }).click();

    await expect.element(question()).not.toBeInTheDocument();
    await expect.element(inUse().getByText(/Your plan from the setup guide/)).toHaveFocus();
    expect(onAccept).toHaveBeenCalledOnce();
    expect(readPlan()?.accepted).toBe(true);
    expect(request).not.toHaveBeenCalled();
  });

  it.each([
    ["the no", false, "Do not use it"],
    ["the removal", true, "Remove the plan"],
  ])("forgets the plan after %s", async (_, accepted, button) => {
    writePlan({ ids: ["dexcom"], accepted });
    const onAccept = vi.fn();
    await render(PlanQuestion, { stage: "core", owner: true, onAccept });

    await page.getByRole("button", { name: button }).click();

    await expect.element(page.getByText("Nocturne does not use the plan.")).toHaveFocus();
    expect(readPlan()).toBeNull();
    expect(guidePlan.accepted.size).toBe(0);
    expect(onAccept).not.toHaveBeenCalled();
  });
});
