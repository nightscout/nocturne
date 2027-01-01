import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { tick } from "svelte";
import { shownAddress } from "#lib/navigation/shown-address.js";
import { livePage, reloadPageData } from "#lib/test-stubs/live-page.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { TenantDto } from "@nocturne/api-client";

const state = vi.hoisted(() => ({
  tenants: [] as TenantDto[],
  afterNavigate: [] as ((nav: { to: { url: URL } | null }) => void)[],
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  afterNavigate: (cb: (typeof state.afterNavigate)[number]) => state.afterNavigate.push(cb),
}));

function navigate(url: string) {
  for (const cb of state.afterNavigate) cb({ to: { url: new URL(url) } });
}
vi.mock("#lib/api/generated/myTenants.generated.remote.js", () => ({
  getMyTenants: () => remoteQuery(() => state.tenants),
}));

import JoinWelcome from "./JoinWelcome.svelte";

function arrive(url: string, scopes: string[]) {
  livePage(url, { effectivePermissions: scopes, tenantSlug: "sam" });
}

beforeEach(() => {
  state.tenants = [{ slug: "sam", displayName: "Sam" }];
  state.afterNavigate.length = 0;
});

describe("JoinWelcome", () => {
  it("welcomes a new member by the tenant's name and strips the marker", async () => {
    arrive("http://sam.localhost/?welcome=1", ["glucose.read"]);

    await render(JoinWelcome);

    await expect.element(page.getByText("You are now viewing Sam's data.")).toBeVisible();
    expect(shownAddress().href).toBe("http://sam.localhost/");
  });

  it("falls back to a nameless line when no tenant name is known, as for a guest", async () => {
    state.tenants = [];
    arrive("http://sam.localhost/?welcome=1", ["glucose.read"]);

    await render(JoinWelcome);

    await expect
      .element(page.getByText("You are now viewing the data shared with you."))
      .toBeVisible();
  });

  it("shows nothing without the marker, and leaves the address", async () => {
    arrive("http://sam.localhost/?days=7", ["glucose.read"]);

    await render(JoinWelcome);

    await expect.element(page.getByTestId("join-welcome")).not.toBeInTheDocument();
    expect(shownAddress().href).toBe("http://sam.localhost/?days=7");
  });

  it("never welcomes the owner, but still strips the marker", async () => {
    arrive("http://sam.localhost/?welcome=1", ["*"]);

    await render(JoinWelcome);

    await vi.waitFor(() => expect(shownAddress().href).toBe("http://sam.localhost/"));
    await expect.element(page.getByTestId("join-welcome")).not.toBeInTheDocument();
  });

  it("stays dismissed when the page loads its data again", async () => {
    arrive("http://sam.localhost/?welcome=1", ["glucose.read"]);

    await render(JoinWelcome);

    await page.getByRole("button", { name: "Dismiss" }).click();
    await expect.element(page.getByTestId("join-welcome")).not.toBeInTheDocument();

    reloadPageData();
    await tick();
    await expect.element(page.getByTestId("join-welcome")).not.toBeInTheDocument();
  });

  it("stays through its own arrival but leaves on the next navigation", async () => {
    arrive("http://sam.localhost/?welcome=1", ["glucose.read"]);

    await render(JoinWelcome);

    await expect.element(page.getByTestId("join-welcome")).toBeVisible();
    navigate("http://sam.localhost/?welcome=1");
    await expect.element(page.getByTestId("join-welcome")).toBeVisible();

    navigate("http://sam.localhost/reports");
    await expect.element(page.getByTestId("join-welcome")).not.toBeInTheDocument();
  });
});
