import { render } from "vitest-browser-svelte";
import { afterEach, expect, it } from "vitest";
import ServedAtGuard from "./ServedAtGuard.svelte";

afterEach(() => {
  delete document.documentElement.dataset.oldDocument;
});

it("shows an old document's values again once the page is live", async () => {
  document.documentElement.dataset.oldDocument = "";

  await render(ServedAtGuard, { servedAt: null });

  expect(document.documentElement.dataset.oldDocument).toBeUndefined();
});
