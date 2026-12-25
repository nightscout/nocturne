import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import type { GoalFactsResponse } from "@nocturne/api-client";
import { makeFacts } from "./goal-fixtures.js";
import GoalMeasurePicker from "./GoalMeasurePicker.svelte";

const GRANTED = ["glucose.read", "reports.read"];

async function show(catalogue: GoalFactsResponse = makeFacts()) {
  const onpreset = vi.fn();
  const onfact = vi.fn();
  await render(GoalMeasurePicker, { catalogue, isOwner: true, granted: GRANTED, onpreset, onfact });
  return { onpreset, onfact, search: page.getByTestId("goal-search") };
}

/** The API's answer for a person whose target group is older or high-risk adults. */
const olderAdults = (): GoalFactsResponse => {
  const facts = makeFacts();
  return { ...facts, presets: [facts.presets[1]], otherGroupPresets: [facts.presets[0]] };
};

describe("the goal editor's measure picker", () => {
  it("lists the consensus presets first, then every measure in closed sections by kind of data", async () => {
    await show();
    await expect
      .element(page.getByRole("heading", { name: "Consensus goals", exact: true }))
      .toBeVisible();
    expect(page.getByTestId("goal-preset").elements()).toHaveLength(6);

    const glucose = page.getByRole("button", { name: /^Glucose/ });
    await expect.element(glucose).toMatchTextContent("6");
    await expect.element(glucose).toHaveAttribute("aria-expanded", "false");
    await expect.element(page.getByTestId("goal-fact").first()).not.toBeVisible();

    await glucose.click();
    await expect.element(page.getByTestId("goal-fact").first()).toBeVisible();
    expect(page.getByTestId("goal-fact").elements()).toHaveLength(6);
    await expect.element(page.getByRole("heading", { name: "Statistics" })).toBeVisible();
  });

  it("lists the presets for the person's target group first and the others last, closed", async () => {
    await show(olderAdults());
    await expect
      .element(page.getByRole("heading", { name: "For older or high-risk adults" }))
      .toBeVisible();
    await expect.element(page.getByTestId("goal-preset").nth(1)).toBeVisible();

    const others = page.getByRole("button", { name: /Consensus goals for other target groups/ });
    await expect.element(others).toMatchTextContent("4");
    const sections = [...document.querySelectorAll("[data-section]")].map(
      (s) => (s as HTMLElement).dataset.section
    );
    expect(sections.at(-1)).toBe("other-groups");

    await expect.element(page.getByTestId("goal-preset").nth(2)).not.toBeVisible();
    await others.click();
    await expect.element(page.getByTestId("goal-preset").nth(5)).toBeVisible();
  });

  it("finds presets and measures by what the reader types, presets first", async () => {
    const { search } = await show();
    await search.fill("time below");

    const presets = page.getByTestId("goal-preset");
    expect(presets.elements()).toHaveLength(2);
    await expect.element(presets.first()).toMatchTextContent("At most 4%, last 14 days");
    await expect
      .element(page.getByTestId("goal-fact"))
      .toMatchTextContent("Glucose · Time in ranges");
  });

  it("finds a measure by its section, group or unit", async () => {
    const { search } = await show();
    await search.fill("statistics");
    const facts = page.getByTestId("goal-fact");
    expect(facts.elements()).toHaveLength(2);
    await expect.element(facts.first()).toMatchTextContent("CV");

    await search.fill("mg/dL");
    await expect.element(page.getByTestId("goal-fact")).toMatchTextContent("Mean glucose");
  });

  it("says so when nothing matches", async () => {
    const { search } = await show();
    await search.fill("ketones");
    await expect
      .element(page.getByTestId("goal-search-none"))
      .toMatchTextContent("No measure has that name. Try a different word.");
  });

  it("takes the first preset found with Enter", async () => {
    const { search, onpreset, onfact } = await show();
    await search.fill("cv");
    await userEvent.keyboard("{Enter}");
    expect(onpreset).toHaveBeenCalledOnce();
    expect(onpreset.mock.calls[0][0].preset).toMatchObject({ field: "cv", value: 36 });
    expect(onfact).not.toHaveBeenCalled();
  });

  it("takes the first measure found with Enter where no preset matches", async () => {
    const { search, onpreset, onfact } = await show();
    await search.fill("mean");
    await userEvent.keyboard("{Enter}");
    expect(onpreset).not.toHaveBeenCalled();
    expect(onfact).toHaveBeenCalledOnce();
    expect(onfact.mock.calls[0][0].field.name).toBe("mean");
  });

  it("passes over a measure with a goal in force, and marks it", async () => {
    const facts = makeFacts();
    facts.facts = facts.facts.map((listed) =>
      listed.fact.field.name === "cv" ? { ...listed, goalInForceId: "goal" } : listed
    );
    const { search, onpreset, onfact } = await show(facts);
    await search.fill("cv");
    await userEvent.keyboard("{Enter}");
    expect(onpreset).not.toHaveBeenCalled();
    expect(onfact).not.toHaveBeenCalled();

    const inForce = page.getByTestId("goal-fact");
    await expect.element(inForce).toBeDisabled();
    await expect.element(inForce).toMatchTextContent("In force");
  });

  it("passes over a measure whose data the reader's access does not include, and says why", async () => {
    const { search, onfact } = await show();
    await search.fill("own range");
    await userEvent.keyboard("{Enter}");
    expect(onfact).not.toHaveBeenCalled();
    await expect.element(page.getByTestId("goal-fact")).toBeDisabled();
    await expect.element(page.getByTestId("goal-unavailable")).toBeVisible();
  });

  it("moves from the search into the list with the down arrow", async () => {
    const { search } = await show();
    await search.fill("cv");
    await userEvent.keyboard("{ArrowDown}");
    expect(document.activeElement?.getAttribute("data-testid")).toBe("goal-preset");
  });
});
