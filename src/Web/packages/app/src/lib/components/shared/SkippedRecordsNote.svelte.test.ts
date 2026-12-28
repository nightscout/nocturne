import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect } from "vitest";
import { page as pageState } from "$app/state";
import { formatMediumDate, formatMediumDateRange } from "#lib/utils/formatting.js";
import SkippedRecordsNote from "./SkippedRecordsNote.svelte";

const initialData = pageState.data;

describe("SkippedRecordsNote", () => {
  afterEach(() => {
    pageState.data = initialData;
  });

  it("links the refused records for a member who can open the list", async () => {
    pageState.data = { user: { name: "Anna" }, effectivePermissions: ["tenant.settings"] };
    await render(SkippedRecordsNote, { refused: 2 });

    await expect
      .element(page.getByRole("link", { name: "Rejected uploads" }))
      .toHaveAttribute("href", "/reports/data-quality/rejected-uploads");
    await expect.element(page.getByText(/They are listed under/)).toBeVisible();
  });

  it.each([
    ["cannot read the list", { effectivePermissions: ["connectors.readwrite"] }],
    ["is limited to 24 hours", { effectivePermissions: ["*"], limitTo24Hours: true }],
  ])("names no list for a member who %s", async (_why, data) => {
    pageState.data = { user: { name: "Anna" }, ...data };
    await render(SkippedRecordsNote, { refused: 1 });

    await expect.element(page.getByText("1 record could not be stored.")).toBeVisible();
    await expect.element(page.getByText(/listed under/)).not.toBeInTheDocument();
    expect(page.getByRole("link").elements()).toHaveLength(0);
  });

  it("says which basal program is active, and what the pump can run", async () => {
    await render(SkippedRecordsNote, {
      unreadableBasalPrograms: [
        { name: "Weekday", keepsEarlierVersion: true, isActive: true },
        { name: "Sick", keepsEarlierVersion: false, isActive: true },
      ],
    });

    await expect
      .element(page.getByText('active basal program "Weekday" and did not update it.'))
      .toMatchTextContent("stays in use, and the pump possibly runs other rates.");
    await expect
      .element(page.getByText('active basal program "Sick" and has no earlier version of it.'))
      .toMatchTextContent("There is no basal rate for this program.");
  });

  it("names each basal program it could not read, and says what is in use", async () => {
    await render(SkippedRecordsNote, {
      unreadableBasalPrograms: [
        { name: "Weekday", keepsEarlierVersion: true },
        { name: "Sick", keepsEarlierVersion: false },
      ],
    });

    await expect
      .element(
        page.getByText(
          'basal program "Weekday" and did not update it. The last version that Nocturne could read stays in use.'
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          'basal program "Sick" and has no earlier version of it. There is no basal rate for this program.'
        )
      )
      .toBeVisible();
  });

  it("says that carbs only the graph shows were left out", async () => {
    const { rerender } = await render(SkippedRecordsNote, { carbsLeftOut: 1 });
    await expect
      .element(
        page.getByText("1 carb entry was not added because only the graph of the source shows it.")
      )
      .toBeVisible();

    await rerender({ carbsLeftOut: 2 });
    await expect
      .element(
        page.getByText(
          "2 carb entries were not added because only the graph of the source shows them."
        )
      )
      .toBeVisible();
  });

  it("names the days that the next syncs get", async () => {
    await render(SkippedRecordsNote, {
      historyToCome: {
        from: new Date(2026, 4, 1, 12).toISOString(),
        to: new Date(2026, 4, 15, 12).toISOString(),
      },
    });

    await expect
      .element(
        page.getByText(
          `In the next syncs, Nocturne gets the records from this time: ${formatMediumDateRange(new Date(2026, 4, 1), new Date(2026, 4, 15))}.`
        )
      )
      .toBeVisible();
  });

  it("names the day before which the next syncs get everything", async () => {
    await render(SkippedRecordsNote, {
      historyToCome: { to: new Date(2026, 4, 15, 12).toISOString() },
    });

    await expect
      .element(
        page.getByText(
          `In the next syncs, Nocturne gets the records from before ${formatMediumDate(new Date(2026, 4, 15))}.`
        )
      )
      .toBeVisible();
  });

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

  it("writes one dose left out of an import in the singular, and several in the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { dosesNotTaken: 1 });

    await expect
      .element(
        page.getByText(
          "1 dose was left out because Nocturne could not read the amount from Nightscout."
        )
      )
      .toBeVisible();

    await rerender({ dosesNotTaken: 4 });
    await expect
      .element(
        page.getByText(
          "4 doses were left out because Nocturne could not read the amounts from Nightscout."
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

  it("writes one dose a sync could not read in the singular, and several in the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { dosesUnreadable: 1 });

    await expect
      .element(
        page.getByText(
          "1 dose was not added or updated because Nocturne could not read the amount or the time. If Nocturne already has an amount for it, that amount does not change."
        )
      )
      .toBeVisible();

    await rerender({ dosesUnreadable: 3 });
    await expect
      .element(
        page.getByText(
          "3 doses were not added or updated because Nocturne could not read the amounts or the times. If Nocturne already has an amount for a dose, that amount does not change."
        )
      )
      .toBeVisible();
  });

  it("writes one food that cannot be told apart in the singular, and several in the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { foodsNotToldApart: 1 });
    await expect
      .element(
        page.getByText(
          "1 food was not added because Nocturne cannot tell it apart from a food with the same time and carbs."
        )
      )
      .toBeVisible();

    await rerender({ foodsNotToldApart: 2 });
    await expect
      .element(
        page.getByText(
          "2 foods were not added because Nocturne cannot tell them apart from foods with the same time and carbs."
        )
      )
      .toBeVisible();
  });

  it("names the days the source did not answer for", async () => {
    await render(SkippedRecordsNote, {
      unansweredDays: [{ from: "2026-03-29", through: "2026-04-25" }],
    });

    await expect
      .element(page.getByText(/did not send the data for\s+Mar 29\s–\sApr 25, 2026\. Records can/))
      .toBeVisible();
  });

  it("writes the carbs in exchanges in the singular and the plural", async () => {
    const { rerender } = await render(SkippedRecordsNote, { carbsInExchanges: 1 });
    await expect
      .element(page.getByText("The carbs of 1 bolus were not added because they are in exchanges."))
      .toBeVisible();

    await rerender({ carbsInExchanges: 2 });
    await expect
      .element(
        page.getByText("The carbs of 2 boluses were not added because they are in exchanges.")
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

  it("writes records with no time in the singular and the plural", async () => {
    await render(SkippedRecordsNote, { undated: 1 });
    await expect
      .element(page.getByText("1 record was not added because it has no date or time."))
      .toBeVisible();

    await render(SkippedRecordsNote, { undated: 4 });
    await expect
      .element(page.getByText("4 records were not added because they have no date or time."))
      .toBeVisible();
  });

  it("writes nothing about time when no record is undated", async () => {
    await render(SkippedRecordsNote, { deleted: 1, undated: 0 });

    await expect.element(page.getByText(/had deleted it/)).toBeVisible();
    await expect.element(page.getByText(/no date or time/)).not.toBeInTheDocument();
  });

  it("writes nothing about another source when no record is held", async () => {
    await render(SkippedRecordsNote, { deleted: 1, heldByAnotherSource: 0 });

    await expect.element(page.getByText(/had deleted it/)).toBeVisible();
    await expect.element(page.getByText(/another source/)).not.toBeInTheDocument();
  });
});
