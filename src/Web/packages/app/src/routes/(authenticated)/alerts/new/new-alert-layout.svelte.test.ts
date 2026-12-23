import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { createRawSnippet } from "svelte";
import { describe, expect, it } from "vitest";
import { page as pageState } from "$app/state";
import Layout from "./+layout.svelte";

const children = createRawSnippet(() => ({ render: () => "<p>The wizard</p>" }));

describe("new alert access", () => {
  it("opens the wizard for a reader who can change alerts", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };

    await render(Layout, { children });

    await expect.element(page.getByText("The wizard")).toBeVisible();
    expect(page.getByText("Access denied").elements()).toHaveLength(0);
  });

  it("says why the wizard does not open for a reader who cannot", async () => {
    pageState.data = { effectivePermissions: ["alerts.read"] };

    await render(Layout, { children });

    await expect.element(page.getByText(/You cannot add an alert\./)).toBeVisible();
    await expect.element(page.getByRole("link", { name: "Back to alerts" })).toBeVisible();
    expect(page.getByText("The wizard").elements()).toHaveLength(0);
    expect(document.title).toBe("New alert · Nocturne");
  });
});
