import { createRawSnippet } from "svelte";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as appPage } from "$app/state";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { collapsed } from "#lib/test-utils/words.js";
import { guidePlan } from "./guide-plan.svelte.js";
import { readPlan, writePlan } from "./plan-storage.js";
import PlanQuestion from "./PlanQuestion.svelte";

const ME = "subject-1";
const signIn = (subjectId: string) => {
  appPage.data = { tenantSlug: "dev", user: { subjectId } };
};
const question = () => page.getByTestId("plan-question");
const text = (words: string) => createRawSnippet(() => ({ render: () => `<p>${words}</p>` }));
const parts = { inUse: text("What is left"), children: text("The page") };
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
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });

    await expect
      .element(question().getByRole("heading", { name: "Use the plan from your link?" }))
      .toBeVisible();
    expect(listed("Nocturne marks these in the setup.")).toEqual([
      "Dexcom",
      "Nightscout",
      "Discord",
    ]);
    expect(listed("This setup has no step for these. Do these from the guide.")).toEqual([
      "A clock",
    ]);
    expect(guidePlan.accepted.size).toBe(0);
    expect(readPlan()?.acceptedBy).toBeUndefined();
    expect(request).not.toHaveBeenCalled();
  });

  it("puts the move from Nightscout with what has no step once the first run is over", async () => {
    await render(PlanQuestion, { stage: "hub", owner: true, ...parts });

    await expect.element(question()).toBeVisible();
    expect(listed("This setup has no step for these. Do these from the guide.")).toEqual([
      "Nightscout",
      "A clock",
    ]);
  });

  it.each([
    ["waits for an answer", undefined],
    ["is in use", ME],
  ])(
    "shows nothing to a person who does not own the site when a plan %s",
    async (_, acceptedBy) => {
      writePlan({ ids: ["dexcom"], acceptedBy });
      const { container } = await render(PlanQuestion, { stage: "core", owner: false, ...parts });

      expect(collapsed(container.textContent)).toBe("The page");
    }
  );

  it("uses the plan after the yes, without a request, and puts the focus on what it did", async () => {
    const request = vi.spyOn(window, "fetch");
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });

    await page.getByRole("button", { name: "Use this plan" }).click();

    await expect.element(question()).not.toBeInTheDocument();
    await expect.element(inUse().getByRole("group", { name: "Your plan" })).toHaveFocus();
    expect(guidePlan.accepted.has("dexcom")).toBe(true);
    expect(readPlan()?.acceptedBy).toBe(ME);
    expect(request).not.toHaveBeenCalled();
  });

  it.each([
    ["the no", undefined, "Do not use it"],
    ["the removal", ME, "Remove the plan"],
  ])("forgets the plan after %s", async (_, acceptedBy, button) => {
    writePlan({ ids: ["dexcom"], acceptedBy });
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });

    await page.getByRole("button", { name: button }).click();

    await expect.element(page.getByText("Nocturne does not use the plan.")).toHaveFocus();
    expect(readPlan()).toBeNull();
    expect(guidePlan.accepted.size).toBe(0);
  });

  it.each([
    ["things that setup has no step for", ["clock", "sms"], "core", "A clock"],
    ["the move from Nightscout, after the first run", ["nightscout"], "hub", "Nightscout"],
    ["an app to move", ["nightscout", "loop"], "hub", "Move Loop with the guide."],
  ] as const)("keeps a plan with only %s as a reminder", async (_, ids, stage, left) => {
    writePlan({ ids: [...ids] });
    await render(PlanQuestion, { stage, owner: true, ...parts });

    await expect
      .element(question().getByRole("heading", { name: "Continue your plan in the setup guide" }))
      .toBeVisible();
    expect(question().element().textContent).toContain(left);
    expect(question().element().textContent).not.toContain("nothing left to do");
    expect(page.getByRole("button", { name: "Use this plan" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Keep this as a reminder" }).click();
    expect(readPlan()).toEqual({ ids: [...ids], acceptedBy: ME });
    await expect.element(inUse()).toBeVisible();
  });

  it("asks nothing of a plan with nothing left at all, and forgets it", async () => {
    writePlan({ ids: ["dexcom"] });
    const known = { connected: new Set(["dexcom"]) };
    await render(PlanQuestion, { stage: "core", owner: true, known, ...parts });

    await expect
      .element(
        question().getByRole("heading", {
          name: "This setup has nothing left to do from your plan",
        })
      )
      .toBeVisible();
    await page.getByRole("button", { name: "Close" }).click();
    expect(readPlan()).toBeNull();
  });

  it("takes the place of the page until the answer, and gives the page back as it was", async () => {
    document.documentElement.dataset.planHeld = "";
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });

    await expect.element(question()).toBeVisible();
    await expect.element(page.getByText("The page")).not.toBeVisible();
    expect(document.documentElement.dataset.planHeld).toBeUndefined();

    await page.getByRole("button", { name: "Use this plan" }).click();
    await expect.element(page.getByText("The page")).toBeVisible();
    await expect.element(inUse().getByText("What is left")).toBeVisible();
  });

  it("takes the focus when it comes while the person is at work, and not on a page load", async () => {
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });
    const title = question().getByRole("heading");
    await expect.element(title).toBeVisible();
    await expect.element(title).not.toHaveFocus();

    await page.getByRole("button", { name: "Do not use it" }).click();
    writePlan({ ids: ["trio"] });
    guidePlan.restore();

    await expect.element(title).toHaveFocus();
  });

  it("does not say on the setup list that a source is marked, as it may be connected", async () => {
    await render(PlanQuestion, { stage: "hub", owner: true, ...parts });

    await expect.element(question()).toBeVisible();
    expect(question().element().textContent).not.toContain("marks these");
    expect(question().element().textContent).toContain("leaves out a source");
  });

  it("puts what the page knows to be connected apart from the marks", async () => {
    await render(PlanQuestion, {
      stage: "core",
      owner: true,
      known: { connected: new Set(["dexcom"]) },
      ...parts,
    });

    await expect.element(question()).toBeVisible();
    expect(listed("These are connected already.")).toEqual(["Dexcom"]);
    expect(listed("Nocturne marks these in the setup.")).toEqual(["Nightscout", "Discord"]);
  });

  it("sends an app of a Nightscout user to the guide, and says what the app covers", async () => {
    writePlan({ ids: ["dexcom", "nightscout", "loop"] });
    await render(PlanQuestion, { stage: "core", owner: true, ...parts });

    await expect.element(question()).toBeVisible();
    expect(listed("Nocturne marks these in the setup.")).toEqual(["Nightscout"]);
    expect(collapsed(question().element().textContent)).toContain(
      "Move Loop with the guide. The people who look at Nightscout move first."
    );
    expect(listed("These need no step. Their data comes with Loop.")).toEqual(["Dexcom"]);
  });

  it("says on the setup list that the guide moves an app if Nightscout is connected", async () => {
    writePlan({ ids: ["glooko", "loop", "myfitnesspal"] });
    const first = await render(PlanQuestion, { stage: "hub", owner: true, ...parts });
    const condition = question().getByText("If Nightscout is connected, move Loop with the guide.");
    await expect.element(condition).toBeVisible();
    await first.unmount();

    writePlan({ ids: ["glooko"] });
    await render(PlanQuestion, { stage: "hub", owner: true, ...parts });
    await expect.element(question()).toBeVisible();
    expect(question().element().textContent).not.toContain("If Nightscout is connected");
  });

  it("puts the way to remove the plan on a row of its own, below what is left", async () => {
    writePlan({ ids: ["dexcom"], acceptedBy: ME });
    await render(PlanQuestion, { stage: "hub", owner: true, ...parts });
    const remove = page.getByRole("button", { name: "Remove the plan" });
    await expect.element(remove).toBeVisible();

    const left = page.getByRole("group", { name: "Your plan" }).element().getBoundingClientRect();
    expect(remove.element().getBoundingClientRect().top).toBeGreaterThanOrEqual(left.bottom);
  });

  it("puts what belongs to a finished row apart", async () => {
    writePlan({ ids: ["guest-link", "email"] });
    await render(PlanQuestion, {
      stage: "hub",
      owner: true,
      known: { closed: new Set(["audience"] as const) },
      ...parts,
    });

    await expect.element(question()).toBeVisible();
    expect(listed("You finished the steps for these, or set them aside.")).toEqual([
      "A guest link",
    ]);
  });
});
