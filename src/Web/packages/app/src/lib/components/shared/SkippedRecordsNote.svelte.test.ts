import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import SkippedRecordsNote from "./SkippedRecordsNote.svelte";

describe("SkippedRecordsNote", () => {
  it("writes one deleted, unsupported and refused record in the singular", async () => {
    await render(SkippedRecordsNote, { deleted: 1, unsupported: 1, refused: 1 });

    await expect
      .element(page.getByText("1 record was not added again because you had deleted it."))
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          "1 record was not added because Nocturne does not store that kind of record."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("1 record could not be stored.", { exact: false }))
      .toBeVisible();
  });

  it("writes several records in the plural", async () => {
    await render(SkippedRecordsNote, { deleted: 2, unsupported: 3, refused: 12 });

    await expect
      .element(page.getByText("2 records were not added again because you had deleted them."))
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          "3 records were not added because Nocturne does not store that kind of record."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("12 records could not be stored.", { exact: false }))
      .toBeVisible();
  });

  it("writes one dose with no insulin and no carbs in the singular, and several in the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { emptyDoses: 1 });

    await expect
      .element(page.getByText("1 dose was not added because it has no insulin and no carbs."))
      .toBeVisible();

    await rerender({ emptyDoses: 4 });
    await expect
      .element(page.getByText("4 doses were not added because they have no insulin and no carbs."))
      .toBeVisible();
  });

  it("writes one dose whose insulin was not taken in the singular, and several in the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { dosesNotTaken: 1 });

    await expect
      .element(
        page.getByText(
          "1 dose of insulin was left out because Nocturne could not read the amount from Nightscout."
        )
      )
      .toBeVisible();

    await rerender({ dosesNotTaken: 4 });
    await expect
      .element(
        page.getByText(
          "4 doses of insulin were left out because Nocturne could not read the amounts from Nightscout."
        )
      )
      .toBeVisible();
  });

  it("writes one record held by another source in the singular", async () => {
    await render(SkippedRecordsNote, { heldByAnotherSource: 1 });

    await expect
      .element(
        page.getByText(
          "1 record was not added because a record from another source has the same ID. Nocturne keeps the record from the other source."
        )
      )
      .toBeVisible();
  });

  it("writes several records held by another source in the plural", async () => {
    await render(SkippedRecordsNote, { heldByAnotherSource: 2 });

    await expect
      .element(
        page.getByText(
          "2 records were not added because records from another source have the same IDs. Nocturne keeps the records from the other source."
        )
      )
      .toBeVisible();
  });

  it("writes nothing about another source when no record is held", async () => {
    await render(SkippedRecordsNote, { deleted: 1, heldByAnotherSource: 0 });

    await expect.element(page.getByText(/had deleted it/)).toBeVisible();
    await expect.element(page.getByText(/another source/)).not.toBeInTheDocument();
  });
});
