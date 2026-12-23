import { createRawSnippet } from "svelte";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { GoalState } from "@nocturne/api-client";
import GoalProposals from "./GoalProposals.svelte";
import { VIEWER, makeGoal } from "./goal-fixtures.js";

const proposals = [
  makeGoal({ id: "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", state: GoalState.Proposed, value: 65 }),
  makeGoal({ id: "ffffffff-ffff-4fff-8fff-ffffffffffff", state: GoalState.Proposed, value: 70 }),
];

describe("the list of proposed goals", () => {
  it("holds one line for each proposal, and nothing a reader can press", async () => {
    await render(GoalProposals, { proposals, viewerId: VIEWER });

    const list = page.getByRole("list", { name: "Proposed goals" });
    await expect.element(list).toBeVisible();
    expect(list.getByRole("listitem").elements()).toHaveLength(2);
    await expect.element(list.getByRole("listitem").first()).toMatchTextContent("at least 65%");
    expect(list.getByRole("button").elements()).toHaveLength(0);
  });

  it("puts what a host gives for a proposal beside its line", async () => {
    const actions = createRawSnippet<[(typeof proposals)[number]]>((proposal) => ({
      render: () => `<button type="button">Answer ${proposal().value}</button>`,
    }));
    await render(GoalProposals, { proposals, viewerId: VIEWER, actions });

    const items = page.getByRole("list", { name: "Proposed goals" }).getByRole("listitem");
    await expect.element(items.nth(0).getByRole("button", { name: "Answer 65" })).toBeVisible();
    await expect.element(items.nth(1).getByRole("button", { name: "Answer 70" })).toBeVisible();
  });

  it("renders nothing for no proposals", async () => {
    const view = await render(GoalProposals, { proposals: [] });

    expect(view.container.querySelector("ul")).toBeNull();
  });
});
