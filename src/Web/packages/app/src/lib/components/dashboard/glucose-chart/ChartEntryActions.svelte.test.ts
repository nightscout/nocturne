import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import type { PointInspection } from "./engine/point-inspection.svelte";

const time = new Date();
const first: EntryRecord = {
  kind: "bolus",
  data: { id: "b1", mills: time.getTime(), insulin: 1 },
};
const second: EntryRecord = {
  kind: "bolus",
  data: { id: "b2", mills: time.getTime(), insulin: 2 },
};

vi.mock("#lib/api/entries.remote.js", () => ({
  getEntryByTreatmentId: vi.fn(() => remoteQuery(() => first)),
}));
vi.mock("#lib/api/fresh-query.js", () => ({
  fresh: async <T>(value: T) => value,
}));

import Harness from "./ChartEntryActionsHarness.test.svelte";

describe("ChartEntryActions", () => {
  it("leaves the fingerstick reading out of the list a marker click opens", async () => {
    const inspection = {
      timestamp: time,
      activeDialog: "picker",
      pickerOptions: [],
      bgCheckSummary: "126 mg/dL",
      close: vi.fn(),
    } as unknown as PointInspection;
    let editTreatment!: (id: string) => Promise<void>;
    await render(Harness, {
      props: {
        inspection,
        findNearby: () => [first, second],
        onready: (edit) => (editTreatment = edit),
      },
    });

    await expect.element(page.getByTestId("point-bg-check")).toBeVisible();

    await editTreatment("b1");

    await expect.element(page.getByTestId("point-bg-check")).not.toBeInTheDocument();
    await expect.element(page.getByRole("dialog")).toBeVisible();
  });
});
