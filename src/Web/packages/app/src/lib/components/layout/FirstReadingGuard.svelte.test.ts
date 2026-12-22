import { render } from "vitest-browser-svelte";
import { afterEach, expect, it } from "vitest";
import FirstReadingGuard from "./FirstReadingGuard.svelte";

afterEach(() => {
  delete document.documentElement.dataset.oldDocument;
});

it("shows an old document's reading again once the page is live", () => {
  document.documentElement.dataset.oldDocument = "";

  render(FirstReadingGuard, { reading: null });

  expect(document.documentElement.dataset.oldDocument).toBeUndefined();
});
