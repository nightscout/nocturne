import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import SkippedRecordsNote from "./SkippedRecordsNote.svelte";

describe("SkippedRecordsNote", () => {
  it("writes one deleted, unsupported and refused record in the singular", async () => {
    render(SkippedRecordsNote, { deleted: 1, unsupported: 1, refused: 1 });

    await expect
      .element(
        page.getByText(
          "1 record was not added again because you had deleted it."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          "1 record was not added because Nocturne does not store that kind of record."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText("1 record could not be stored.", { exact: false })
      )
      .toBeVisible();
  });

  it("writes several records in the plural", async () => {
    render(SkippedRecordsNote, { deleted: 2, unsupported: 3, refused: 12 });

    await expect
      .element(
        page.getByText(
          "2 records were not added again because you had deleted them."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          "3 records were not added because Nocturne does not store that kind of record."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText("12 records could not be stored.", { exact: false })
      )
      .toBeVisible();
  });
});
