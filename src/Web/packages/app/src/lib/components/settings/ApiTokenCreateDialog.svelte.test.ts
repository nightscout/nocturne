import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";

let createImpl: (body?: unknown) => Promise<{ id?: string; token?: string }>;

let scopeOptions: { current?: unknown; error?: unknown };

vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: (body: unknown) => createImpl(body),
  getScopeOptions: () => scopeOptions,
}));

import ApiTokenCreateDialog from "./ApiTokenCreateDialog.svelte";

const prefilled = {
  open: true,
  prefillLabel: "Follower phone",
  prefillScopes: ["glucose.read"],
};

const submit = () =>
  page.getByRole("dialog").getByRole("button", { name: "Create token" }).click();

beforeEach(() => {
  createImpl = () => Promise.resolve({ id: "grant-1", token: "noc_created" });
  scopeOptions = {
    current: {
      delegableScopes: [
        "glucose.read",
        "glucose.readwrite",
        "connectors.read",
        "connectors.readwrite",
      ],
      coverage: [],
    },
  };
});

describe("ApiTokenCreateDialog", () => {
  it("sends the 24-hour limit the creator ticked", async () => {
    const create = vi.fn((_body?: unknown) =>
      Promise.resolve({ id: "grant-1", token: "noc_created" })
    );
    createImpl = create;
    render(ApiTokenCreateDialog, prefilled);

    await page.getByLabelText("Only last 24 hours").click();
    await submit();

    await expect.element(page.getByText("Token created")).toBeVisible();
    expect(create).toHaveBeenCalledWith(
      expect.objectContaining({
        label: "Follower phone",
        scopes: ["glucose.read"],
        limitTo24Hours: true,
      })
    );
  });

  it("shows the token with the base URL an app also needs", async () => {
    const onCreated = vi.fn();
    render(ApiTokenCreateDialog, {
      ...prefilled,
      baseUrl: "https://example.test",
      onCreated,
    });

    await submit();

    await expect
      .element(page.getByRole("textbox", { name: "API token" }))
      .toHaveValue("noc_created");
    await expect
      .element(page.getByRole("textbox", { name: "Base URL" }))
      .toHaveValue("https://example.test");
    await expect
      .element(page.getByRole("button", { name: "Copy base URL" }))
      .toBeVisible();
    expect(onCreated).toHaveBeenCalledWith("grant-1");
  });

  it("keeps the form open with the reason when the create fails", async () => {
    createImpl = async () => error(409, "Label already used.");
    render(ApiTokenCreateDialog, prefilled);

    await submit();

    await expect.element(page.getByText("Label already used.")).toBeVisible();
    await expect
      .element(page.getByRole("textbox", { name: "Label" }))
      .toHaveValue("Follower phone");
  });

  it("creates a token with each tier of data source access", async () => {
    const create = vi.fn((_body?: unknown) =>
      Promise.resolve({ id: "grant-1", token: "noc_created" })
    );
    createImpl = create;
    render(ApiTokenCreateDialog, { ...prefilled, prefillScopes: [] });

    await page
      .getByRole("button", { name: "Data sources", exact: true })
      .click();
    await page
      .getByRole("option", { name: "Read & write", exact: true })
      .click();
    await submit();

    await expect.element(page.getByText("Token created")).toBeVisible();
    expect(create).toHaveBeenCalledWith(
      expect.objectContaining({
        scopes: ["connectors.read", "connectors.readwrite"],
      })
    );
  });

  it("offers no permission and no create until the permissions load", async () => {
    scopeOptions = {};
    render(ApiTokenCreateDialog, prefilled);

    await expect.element(page.getByText("Loading permissions")).toBeVisible();
    expect(
      page.getByRole("button", { name: "Blood glucose" }).elements()
    ).toHaveLength(0);
    await expect
      .element(
        page.getByRole("dialog").getByRole("button", { name: "Create token" })
      )
      .toBeDisabled();
  });

  it("offers no create while a permission is above the caller's own access", async () => {
    scopeOptions = {
      current: {
        delegableScopes: [
          "health.read",
          "glucose.read",
          "treatments.read",
          "treatments.readwrite",
          "connectors.read",
          "connectors.readwrite",
        ],
        coverage: [{ scope: "health.readwrite", covers: ["health.read"] }],
      },
    };
    render(ApiTokenCreateDialog, {
      ...prefilled,
      prefillScopes: ["health.readwrite", "glucose.read"],
    });

    const createButton = page
      .getByRole("dialog")
      .getByRole("button", { name: "Create token" });
    await expect
      .element(
        page.getByText(
          "Some permissions are above your own access. Set them lower to create the token."
        )
      )
      .toBeVisible();
    await expect.element(createButton).toBeDisabled();

    await page
      .getByRole("button", { name: "All health data", exact: true })
      .click();
    await page.getByRole("option", { name: "No access", exact: true }).click();

    await expect.element(createButton).toBeEnabled();
  });

  it("says the permissions did not load and offers no create", async () => {
    scopeOptions = { error: new Error("down") };
    render(ApiTokenCreateDialog, prefilled);

    await expect
      .element(
        page.getByText(
          "Cannot load the permissions. Close this window and try again."
        )
      )
      .toBeVisible();
    expect(
      page.getByRole("button", { name: "Blood glucose" }).elements()
    ).toHaveLength(0);
    await expect
      .element(
        page.getByRole("dialog").getByRole("button", { name: "Create token" })
      )
      .toBeDisabled();
  });
});
