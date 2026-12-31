import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import Harness from "./ReportsLayoutHarness.test.svelte";

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

const body = page.getByText("Report body");
const note = page.getByText(/Not available with your access/);

async function open(report: string, isShareHost: boolean, effectivePermissions: string[]) {
  pageState.url = new URL(`http://localhost/reports/${report}`) as typeof pageState.url;
  pageState.data = { isShareHost, effectivePermissions };
  await render(Harness, { oncontext: () => {} });
}

describe("a report on a public share", () => {
  afterEach(() => {
    pageState.data = {};
  });

  it("says that the glucose is not shared in place of a report of it", async () => {
    await open("glucose-distribution", true, ["reports.read"]);

    await expect.element(note).toMatchTextContent(/: Blood glucose\s*$/);
    await expect.element(body).not.toBeInTheDocument();
  });

  it("names the part that is not shared above the rest of the report", async () => {
    await open("comparison", true, ["reports.read", "glucose.read"]);

    await expect.element(note).toMatchTextContent(/: Insulin, Carbs\s*$/);
    await expect.element(body).toBeInTheDocument();
  });

  it.each([
    {
      name: "a share of the category",
      isShareHost: true,
      granted: ["reports.read", "glucose.read"],
    },
    {
      name: "a member, whom reports.read gives every figure",
      isShareHost: false,
      granted: ["reports.read"],
    },
  ])("shows the report without a note to $name", async ({ isShareHost, granted }) => {
    await open("glucose-distribution", isShareHost, granted);

    await expect.element(body).toBeInTheDocument();
    await expect.element(note).not.toBeInTheDocument();
  });
});
