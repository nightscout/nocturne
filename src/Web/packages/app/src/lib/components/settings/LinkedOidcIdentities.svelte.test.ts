import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  relayNeedsPasskey: false,
  identities: [] as Record<string, unknown>[],
}));

vi.mock("#lib/api/generated/oidcs.generated.remote.js", () => ({
  getLinkedIdentities: () =>
    remoteQuery(() => ({
      identities: state.identities,
      relayNeedsPasskey: state.relayNeedsPasskey,
    })),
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
    state.identities = [];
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

  it("names the account a relay link uses and offers the relay again for a link that stopped working", async () => {
    state.identities = [
      {
        id: "a",
        providerId: "7c1d2e3f-0000-4000-8000-000000000002",
        providerName: "Nocturne Relay",
        isNocturneRelay: true,
        upstreamProvider: "github",
        needsRelink: true,
      },
    ];

    await openPicker();

    await expect.element(page.getByText("with GitHub")).toBeVisible();
    await expect.element(page.getByText("Link again", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Nocturne Relay" })).toBeEnabled();
  });

  it("keeps the sign-in method an owner needs beside the relay and says why", async () => {
    state.identities = [
      {
        id: "a",
        providerId: "7c1d2e3f-0000-4000-8000-000000000001",
        providerName: "Acme ID",
        keptForOwnerSignIn: true,
      },
    ];
    render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 2 } });

    await expect
      .element(page.getByText(/Without this sign-in method, you can sign in only through Nocturne/))
      .toBeVisible();
    await expect
      .element(page.getByTitle("Add a passkey before you remove this sign-in method."))
      .toBeDisabled();
  });

  describe("the account at each provider", () => {
    beforeEach(() => {
      state.identities = [
        {
          id: "identity-1",
          providerId: "github",
          providerName: "GitHub",
          loginName: "octocat",
          email: "member@example.com",
        },
        {
          id: "identity-2",
          providerId: "apple",
          providerName: "Apple",
          email: "other@example.com",
        },
        {
          id: "identity-3",
          providerId: "google",
          providerName: "Google",
          displayName: "Mona Lisa",
          email: "mona@example.com",
        },
      ];
    });

    it("names the account at each provider that gives one", async () => {
      render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await expect.element(page.getByText("octocat")).toBeVisible();
      await expect.element(page.getByText("member@example.com")).toBeVisible();
      expect(page.getByTestId("linked-login-name").elements()).toHaveLength(1);
    });

    it("labels a display name as a name, so it does not read as the account's login", async () => {
      render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await expect
        .element(page.getByTestId("linked-display-name"))
        .toHaveTextContent("Name: Mona Lisa");
      expect(page.getByTestId("linked-display-name").elements()).toHaveLength(1);
    });

    it("names the account to remove", async () => {
      render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await page.getByRole("button").nth(1).click();

      await expect
        .element(page.getByText("remove the GitHub sign-in method for octocat?"))
        .toBeVisible();
    });
  });
});
