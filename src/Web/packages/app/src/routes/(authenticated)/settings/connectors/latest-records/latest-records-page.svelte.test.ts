import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { LatestRecordType, RecordHiddenReason, type LatestRecords } from "@nocturne/api-client";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

let answer: () => LatestRecords;
let failure: unknown;
const asked = vi.hoisted(() => vi.fn());

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getLatestRecords: (args: unknown) => {
    asked(args);
    return failure ? remoteQueryError(failure) : remoteQuery(() => answer());
  },
}));

import { page } from "$app/state";
import LatestRecordsPage from "./+page.svelte";

const at = Date.UTC(2026, 11, 20, 12, 0);
const minute = 60_000;

const full: LatestRecords = {
  name: "Loop phone",
  limitPerType: 20,
  windowDays: 30,
  typesWithheld: false,
  limitedTo24Hours: false,
  types: [
    {
      type: LatestRecordType.SensorGlucose,
      records: [
        {
          id: "1",
          mills: at - 300 * minute,
          receivedMills: at,
          hiddenBy: RecordHiddenReason.CopyOfAnother,
          record: { mgdl: 142, additionalProperties: { rawbg: 7 } },
        },
        { id: "2", mills: at - 5 * minute, receivedMills: at - minute, record: { mgdl: 99 } },
      ],
    },
    {
      type: LatestRecordType.ApsSnapshot,
      records: [
        {
          id: "3",
          mills: at,
          receivedMills: at,
          record: { iob: 1.5, loopJson: '{"version":"3"}' },
        },
      ],
    },
  ],
};

describe("latest records page", () => {
  beforeEach(() => {
    asked.mockClear();
    answer = () => full;
    failure = undefined;
    page.url = new URL("http://localhost/settings/connectors/latest-records?source=token%3Aabc");
  });

  it("asks for the source in its address and lists each type in the served order", async () => {
    await render(LatestRecordsPage);

    expect(asked).toHaveBeenCalledWith({ source: "token:abc" });
    await expect.element(browserPage.getByText("Loop phone")).toBeVisible();
    await expect.element(browserPage.getByRole("heading", { name: "Glucose" })).toBeVisible();
    await expect.element(browserPage.getByRole("heading", { name: "Loop status" })).toBeVisible();
    const rows = browserPage.getByRole("list").first().getByRole("listitem");
    await expect.element(rows.nth(0)).toMatchTextContent("142 mg/dL");
    await expect.element(rows.nth(1)).toMatchTextContent("99 mg/dL");
    await expect.element(browserPage.getByText(/not the original upload/)).toBeVisible();
  });

  it("tells why the app does not show a record", async () => {
    await render(LatestRecordsPage);

    const rows = browserPage.getByRole("list").first().getByRole("listitem");
    await expect.element(rows.nth(0)).toMatchTextContent("another source sent the same record");
    await expect.element(rows.nth(1)).not.toMatchTextContent("Not shown");
  });

  it("opens the stored values and the extra fields of a record", async () => {
    await render(LatestRecordsPage);

    const row = browserPage.getByRole("list").first().getByRole("listitem").nth(0);
    await row.getByText("Stored values").click();
    await expect.element(row.getByText('"mgdl": 142')).toBeVisible();
    await expect.element(row.getByText('"rawbg": 7')).toBeVisible();
  });

  it("links to the rejected uploads only when some name the source", async () => {
    answer = () => ({ ...full, rejectedUploads: 3 });
    const { unmount } = await render(LatestRecordsPage);
    await expect
      .element(browserPage.getByText(/have 3 entries with the name of this source/))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "Rejected uploads" }))
      .toHaveAttribute("href", "/reports/data-quality/rejected-uploads");
    await unmount();

    for (const rejectedUploads of [0, undefined]) {
      answer = () => ({ ...full, rejectedUploads });
      const again = await render(LatestRecordsPage);
      await expect.element(browserPage.getByText("Loop phone")).toBeVisible();
      expect(browserPage.getByRole("link", { name: "Rejected uploads" }).elements()).toHaveLength(
        0
      );
      await again.unmount();
    }
  });

  it("points to the rejected uploads when nothing arrived, though none names the source", async () => {
    answer = () => ({ ...full, types: [], rejectedUploads: 0 });
    await render(LatestRecordsPage);

    await expect.element(browserPage.getByRole("link", { name: "Rejected uploads" })).toBeVisible();
  });

  it("tells when no record arrived, and what the viewer's access leaves out", async () => {
    answer = () => ({ ...full, types: [], typesWithheld: true, limitedTo24Hours: true });
    await render(LatestRecordsPage);

    await expect.element(browserPage.getByText("No records", { exact: true })).toBeVisible();
    await expect.element(browserPage.getByText(/does not include all types/)).toBeVisible();
    await expect.element(browserPage.getByText(/in the last 24 hours/)).toBeVisible();
  });

  it("tells when the connection does not exist", async () => {
    failure = Object.assign(new Error("Not found"), { status: 404 });
    await render(LatestRecordsPage);

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("Could not find this connection");
  });

  it("asks for nothing without a source", async () => {
    page.url = new URL("http://localhost/settings/connectors/latest-records");
    await render(LatestRecordsPage);

    await expect.element(browserPage.getByText("No connection selected")).toBeVisible();
    expect(asked).not.toHaveBeenCalled();
  });
});
