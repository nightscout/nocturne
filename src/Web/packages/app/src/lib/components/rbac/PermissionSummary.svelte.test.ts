import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import PermissionSummary from "./PermissionSummary.svelte";

describe("PermissionSummary", () => {
  it("shows read and write levels under the shared category labels", async () => {
    await render(PermissionSummary, {
      props: { permissions: ["glucose.read", "treatments.readwrite"] },
    });

    await expect.element(page.getByText("Blood glucose", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Treatments", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Read & write", { exact: true })).toBeVisible();
  });

  it("lists the permissions that another permission covers", async () => {
    await render(PermissionSummary, {
      props: { permissions: ["tenant.settings", "alerts.readwrite", "audit.manage"] },
    });

    await expect.element(page.getByText("Site settings", { exact: true })).toBeVisible();
    for (const covered of ["Data sources", "Silence alarms", "View audit logs"])
      await expect.element(page.getByText(covered, { exact: true })).toBeVisible();
  });

  it("collapses a full-access grant to one row", async () => {
    await render(PermissionSummary, { props: { permissions: ["*", "glucose.read"] } });

    await expect.element(page.getByText("All permissions", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Blood glucose", { exact: true })).not.toBeInTheDocument();
  });
});
