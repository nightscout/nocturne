import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import PrivacyPage from "./+page.svelte";

const props = (usageTrackingOn: boolean | null) =>
  ({ data: { usageTrackingOn }, params: {}, form: null }) as never;

describe("the privacy page", () => {
  it.each([
    [true, /Usage tracking is on for this server\./],
    [false, /Usage tracking is off for this server\./],
  ])("says whether usage tracking is on: %s", async (on, text) => {
    await render(PrivacyPage, props(on));

    await expect.element(page.getByTestId("usage-tracking-status")).toMatchTextContent(text);
  });

  it("states what is sent, and no status, when the server does not answer", async () => {
    await render(PrivacyPage, props(null));

    await expect
      .element(
        page.getByText(
          "Servers with more than 20 active sites also send their domain, so that the project can contact the people who run large servers."
        )
      )
      .toBeVisible();
    await expect.element(page.getByTestId("usage-tracking-status")).not.toBeInTheDocument();
  });
});
