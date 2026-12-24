import { render } from "vitest-browser-svelte";
import { beforeEach, expect, it, vi } from "vitest";
import { page as appPage } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { openingKey } from "#lib/reports/opening.js";

const shown = vi.hoisted(() => vi.fn());
const asked = vi.hoisted(() => vi.fn());
const today = vi.hoisted(() => ({ query: undefined as unknown }));

vi.mock("#lib/api/reports.remote.js", () => ({ getReportsToday: () => today.query }));
vi.mock("./ComparisonReport.svelte", () => ({
  default: (_anchor: unknown, props: { today: unknown }) => shown(props.today),
}));

import ComparisonPage from "./+page.svelte";

beforeEach(() => {
  shown.mockClear();
  asked.mockClear();
  const read = () => {
    asked();
    return "asked day";
  };
  // Not asked yet, as a query is when its page opens.
  today.query = remoteQuery(read, { ready: () => false });
  return () => {
    delete appPage.data.opening;
  };
});

it("compares up to the day its document brought, and asks for none", async () => {
  appPage.data.opening = {
    servedAt: Date.now(),
    answers: { [openingKey("getReportsToday", {})]: Promise.resolve("sent day") },
  };
  await render(ComparisonPage);

  await vi.waitFor(() => expect(shown).toHaveBeenCalledWith("sent day"));
  expect(asked).not.toHaveBeenCalled();
});

it("asks for the day when no document brought it", async () => {
  await render(ComparisonPage);

  await vi.waitFor(() => expect(shown).toHaveBeenCalledWith("asked day"));
});
