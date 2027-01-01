import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import KeyRound from "@lucide/svelte/icons/key-round";
import SecurityCredentialCard from "./SecurityCredentialCard.svelte";

const props = {
  title: "Authenticator apps",
  description: "Use an app.",
  icon: KeyRound,
  addLabel: "Add",
  isAdding: false,
  isRemoving: false,
  canRemove: true,
  onAdd: () => {},
  onRemove: () => {},
};

describe("SecurityCredentialCard", () => {
  it("keeps the title as written and does not repeat it in the empty state", async () => {
    await render(SecurityCredentialCard, { ...props, credentials: [] });

    await expect.element(page.getByText("Authenticator apps")).toBeVisible();
    await expect
      .element(page.getByText("None registered. Add one to have more ways to sign in."))
      .toBeVisible();
  });

  it("names a credential that has no label without the title", async () => {
    await render(SecurityCredentialCard, { ...props, credentials: [{ id: "a" }] });

    await expect.element(page.getByText("Unnamed credential")).toBeVisible();
  });

  it("removes the credential that its button names", async () => {
    const onRemove = vi.fn();
    const credentials = [{ id: "a", label: "Phone" }, { id: "b" }];
    await render(SecurityCredentialCard, { ...props, credentials, onRemove });

    await page.getByRole("button", { name: "Remove unnamed credential" }).click();
    await page.getByRole("button", { name: "Remove Phone" }).click();

    expect(onRemove.mock.calls).toEqual([[credentials[1]], [credentials[0]]]);
  });

  it("states the maximum once it is reached", async () => {
    await render(SecurityCredentialCard, {
      ...props,
      credentials: [{ id: "a", label: "One" }],
      maxCredentials: 1,
    });

    await expect.element(page.getByText("The maximum is 1. You cannot add more.")).toBeVisible();
  });

  it("gives the reason it was handed for a credential that cannot be removed", async () => {
    await render(SecurityCredentialCard, {
      ...props,
      credentials: [{ id: "a", label: "One" }],
      canRemove: false,
      cannotRemoveReason: "Keep at least one passkey.",
    });

    await expect.element(page.getByText("Keep at least one passkey.")).toBeVisible();
    await expect
      .element(page.getByText("You cannot remove your only credential", { exact: false }))
      .not.toBeInTheDocument();
  });
});
