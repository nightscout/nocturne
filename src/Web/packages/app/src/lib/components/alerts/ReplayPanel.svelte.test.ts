import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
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

  describe("the link to Day in review", () => {
    afterEach(() => {
      pageState.data = {};
    });
    const link = page.getByRole("link", { name: "Day in review" });

    it("opens the replayed day for a viewer who may open the report", async () => {
      pageState.data = { user: {}, effectivePermissions: ["*"] };
      await render(ReplayPanel, { initialCustomDate: "2026-02-03" });

      await expect.element(link).toHaveAttribute("href", "/reports/day-in-review?date=2026-02-03");
    });

    it("is not there for a viewer who may not read treatments", async () => {
      pageState.data = {
        user: {},
        effectivePermissions: ["alerts.read", "glucose.read", "devices.read", "reports.read"],
      };
      await render(ReplayPanel, { initialCustomDate: "2026-02-03" });

      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(link).not.toBeInTheDocument();
    });
  });
});
