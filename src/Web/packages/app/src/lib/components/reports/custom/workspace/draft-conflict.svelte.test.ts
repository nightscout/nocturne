import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import DraftConflict from "./DraftConflict.svelte";
import type { ReportSummary } from "./report-summary.js";

const mine: ReportSummary = {
  name: "Your new report",
  title: "My mornings",
  blocks: ["Breakfast"],
  state: "a",
};
const theirs: ReportSummary = {
  name: "Ambulatory glucose profile",
  title: "Ambulatory glucose profile",
  blocks: ["Key figures", "Glucose pattern over the day"],
  state: "b",
};

async function conflict() {
  const onkeep = vi.fn();
  const ondiscard = vi.fn();
  await render(DraftConflict, {
    props: { kind: "open", mine, theirs, changedAt: null, onkeep, ondiscard },
  });
  return { onkeep, ondiscard };
}

describe("a report page opening a report over an unsaved new report", () => {
  it("says which report would replace the member's changes, and what differs", async () => {
    await conflict();

    await expect
      .element(
        page.getByText(
          'You have unsaved changes to a new report. Opening "Ambulatory glucose profile" replaces them.'
        )
      )
      .toBeInTheDocument();
    await expect
      .element(page.getByTestId("conflict-differences"))
      .toMatchTextContent(
        /Only "Ambulatory glucose profile" has these blocks: Key figures.+Glucose pattern over the day\./
      );
    await expect
      .element(page.getByTestId("conflict-differences"))
      .toMatchTextContent("Only your changes have these blocks: Breakfast.");
    await expect
      .element(page.getByTestId("conflict-differences"))
      .not.toMatchTextContent("saved name");
  });

  it("keeps the member's changes, or discards them for the report the page opens", async () => {
    const { onkeep, ondiscard } = await conflict();

    await page.getByRole("button", { name: "Keep my changes" }).click();
    expect(onkeep).toHaveBeenCalledOnce();
    await page.getByRole("button", { name: "Discard my changes" }).click();
    expect(ondiscard).toHaveBeenCalledOnce();
  });
});
