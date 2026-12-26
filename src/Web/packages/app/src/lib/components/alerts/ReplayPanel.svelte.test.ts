import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const replayFailure: { error: unknown } = vi.hoisted(() => ({ error: null }));

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  replay: () => Promise.reject(replayFailure.error),
  replayDryRun: () => Promise.reject(replayFailure.error),
}));
vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () => remoteQuery(() => []),
}));

import ReplayPanel from "./ReplayPanel.svelte";

describe("ReplayPanel", () => {
  beforeEach(() => {
    replayFailure.error = new Error("network down");
  });

  it("asks the user to try again when the replay fails for no stated reason", async () => {
    await render(ReplayPanel, {});

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Failed to run replay. Try again.");
  });

  it("shows the reason the server gave for refusing the replay", async () => {
    replayFailure.error = { status: 400, body: { message: "The window is longer than 7 days." } };

    await render(ReplayPanel, {});

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The window is longer than 7 days.");
  });

  it.each(["Pacific/Kiritimati", "Pacific/Niue"])(
    "links the picked day by its name, whatever the patient's zone: %s",
    async (reportTimeZone) => {
      const { data } = pageState;
      pageState.data = { reportTimeZone };
      try {
        await render(ReplayPanel, { initialCustomDate: "2026-03-15" });

        await expect
          .element(page.getByRole("link", { name: "Day in review" }))
          .toHaveAttribute("href", "/reports/day-in-review?date=2026-03-15");
      } finally {
        pageState.data = data;
      }
    }
  );
});
