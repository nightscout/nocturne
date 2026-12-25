import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { V4SummaryResponse } from "#lib/api/index.js";

const served = vi.hoisted(() => ({
  kept: undefined as V4SummaryResponse | undefined,
  first: undefined as V4SummaryResponse | undefined,
}));

vi.mock("#lib/stores/current-glucose-status.svelte.js", () => ({
  keptSummary: () => served.kept,
}));
vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  tryGetRealtimeStore: () => ({ firstSummary: served.first }),
}));

import PrimaryCgmNotice from "./PrimaryCgmNotice.svelte";

const withNotice = (state: string, name?: string) =>
  ({ primaryCgm: { state, name } }) as V4SummaryResponse;

describe("PrimaryCgmNotice", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["devices.readwrite"] };
    served.kept = undefined;
    served.first = undefined;
  });

  it.each([
    ["Dexcom G7", "Primary CGM not sending: Dexcom G7"],
    [undefined, "Primary CGM not sending"],
  ])("says that the primary does not send (%s)", async (name, title) => {
    served.first = withNotice("NotSending", name);
    await render(PrimaryCgmNotice);

    await expect.element(page.getByText(title, { exact: true })).toBeVisible();
  });

  it("links to the device settings when the primary is not in use", async () => {
    served.kept = withNotice("NotInUse", "Dexcom G7");
    await render(PrimaryCgmNotice);

    await expect
      .element(page.getByRole("link", { name: "Choose the new primary CGM" }))
      .toHaveAttribute("href", "/settings/patient");
  });

  it("offers a reader who cannot change the devices no choice", async () => {
    pageState.data = { effectivePermissions: ["devices.read"] };
    served.kept = withNotice("NotInUse", "Dexcom G7");
    await render(PrimaryCgmNotice);

    await expect.element(page.getByRole("alert")).toBeVisible();
    expect(page.getByRole("link").elements()).toHaveLength(0);
  });

  it("shows nothing when the kept summary has no notice, whatever the document's said", async () => {
    served.kept = {} as V4SummaryResponse;
    served.first = withNotice("NotSending");
    await render(PrimaryCgmNotice);

    expect(page.getByRole("alert").elements()).toHaveLength(0);
  });
});
