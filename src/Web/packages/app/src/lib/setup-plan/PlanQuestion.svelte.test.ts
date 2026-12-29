import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as appPage } from "$app/state";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { collapsed } from "#lib/test-utils/words.js";
import { guidePlan } from "./guide-plan.svelte.js";
import { readPlan, writePlan } from "./plan-storage.js";
import PlanQuestion from "./PlanQuestion.svelte";

const ME = "dev.subject-1";
const signIn = (subjectId: string) => {
  appPage.data = { tenantSlug: "dev", user: { subjectId } };
};
const question = () => page.getByTestId("plan-question");
const listed = (title: string) =>
  [...question().getByText(title).element().parentElement!.querySelectorAll("li")].map((item) =>
    collapsed(item.textContent)
  );
const inUse = () => page.getByTestId("plan-in-use");

beforeEach(() => {
  signIn("subject-1");
  writePlan({ ids: ["dexcom", "nightscout", "discord", "clock"] });
});
afterEach(() => {
  appPage.data = {};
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
    expect(readPlan()?.acceptedBy).toBeUndefined();
    expect(request).not.toHaveBeenCalled();
  });

  it("puts the move from Nightscout with what has no step once the first run is over", async () => {
    await render(PlanQuestion, { stage: "hub", owner: true });

    await expect.element(question()).toBeVisible();
    expect(listed("This setup has no step for these")).toEqual(["Nightscout", "A clock"]);
  });

  it.each([
    ["waits for an answer", undefined],
    ["is in use", ME],
  ])(
    "shows nothing to a person who does not own the site when a plan %s",
    async (_, acceptedBy) => {
      writePlan({ ids: ["dexcom"], acceptedBy });
      const { container } = await render(PlanQuestion, { stage: "core", owner: false });

      expect(container.textContent?.trim()).toBe("");
    }
  );

  it("uses the plan after the yes, without a request, and puts the focus on what it did", async () => {
    const request = vi.spyOn(window, "fetch");
    await render(PlanQuestion, { stage: "core", owner: true });

    await page.getByRole("button", { name: "Use this plan" }).click();

    await expect.element(question()).not.toBeInTheDocument();
    await expect.element(inUse().getByText(/Your plan from the setup guide/)).toHaveFocus();
    expect(guidePlan.accepted.has("dexcom")).toBe(true);
    expect(readPlan()?.acceptedBy).toBe(ME);
    expect(request).not.toHaveBeenCalled();
  });

  it.each([
    ["the no", undefined, "Do not use it"],
    ["the removal", ME, "Remove the plan"],
  ])("forgets the plan after %s", async (_, acceptedBy, button) => {
    writePlan({ ids: ["dexcom"], acceptedBy });
    await render(PlanQuestion, { stage: "core", owner: true });

    await page.getByRole("button", { name: button }).click();

    await expect.element(page.getByText("Nocturne does not use the plan.")).toHaveFocus();
    expect(readPlan()).toBeNull();
    expect(guidePlan.accepted.size).toBe(0);
  });

  it.each([
    ["only things that setup has no step for", ["clock", "sms"], "core"],
    ["only the move from Nightscout, after the first run", ["nightscout"], "hub"],
  ] as const)("asks nothing of a plan with %s, and says why", async (_, ids, stage) => {
    writePlan({ ids: [...ids] });
    await render(PlanQuestion, { stage, owner: true });

    await expect
      .element(question().getByRole("heading", { name: "This setup has no step for your plan" }))
      .toBeVisible();
    expect(listed("In the plan")).toHaveLength(ids.length);
    expect(page.getByRole("button", { name: "Use this plan" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Close" }).click();
    expect(readPlan()).toBeNull();
  });

  it("does not say that a plan is marked where nothing of it is", async () => {
    writePlan({ ids: ["nightscout"], acceptedBy: ME });
    const { container } = await render(PlanQuestion, { stage: "hub", owner: true });

    expect([...guidePlan.accepted]).toEqual(["nightscout"]);
    expect(container.textContent?.trim()).toBe("");
  });
});
