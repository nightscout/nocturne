import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({ relayNeedsPasskey: false }));

vi.mock("#lib/api/generated/oidcs.generated.remote.js", () => ({
  getLinkedIdentities: () =>
    remoteQuery(() => ({ identities: [], relayNeedsPasskey: state.relayNeedsPasskey })),
  unlinkIdentity: vi.fn(),
}));

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getProvidersInfo: () =>
    remoteQuery(() => ({
      providers: [
        { id: "7c1d2e3f-0000-4000-8000-000000000001", name: "Acme ID" },
        {
          id: "7c1d2e3f-0000-4000-8000-000000000002",
          name: "Nocturne Relay",
          isNocturneRelay: true,
        },
      ],
    })),
}));

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import LinkedOidcIdentities from "./LinkedOidcIdentities.svelte";

async function openPicker() {
  render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 1 } });
  await page.getByRole("button", { name: "Link an account" }).click();
}

describe("LinkedOidcIdentities", () => {
  beforeEach(() => {
    state.relayNeedsPasskey = false;
  });

  it("disables Nocturne Relay for an owner without a passkey and says why", async () => {
    state.relayNeedsPasskey = true;

    await openPicker();

    await expect.element(page.getByRole("button", { name: "Nocturne Relay" })).toBeDisabled();
    await expect
      .element(
        page.getByText("You own a site. Add a passkey before you link Nocturne Relay sign-in.")
      )
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Acme ID" })).toBeEnabled();
  });

  it("offers Nocturne Relay when nothing stops the link", async () => {
    await openPicker();

    await expect.element(page.getByRole("button", { name: "Nocturne Relay" })).toBeEnabled();
    await expect
      .element(page.getByText("Add a passkey before you link", { exact: false }))
      .not.toBeInTheDocument();
  });
});
