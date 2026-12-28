import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const ACME = "7c1d2e3f-0000-4000-8000-000000000001";
const RELAY = "7c1d2e3f-0000-4000-8000-000000000002";

const relayChoices = [
  { id: RELAY, name: "GitHub", isNocturneRelay: true, upstream: "github" },
  { id: RELAY, name: "Discord", isNocturneRelay: true, upstream: "discord" },
];

const state = vi.hoisted(() => ({
  hardNavigate: vi.fn((_url: string) => {}),
  relayNeedsPasskey: false,
  unread: undefined as unknown,
  identities: [] as Record<string, unknown>[],
  providers: [] as Record<string, unknown>[],
}));

vi.mock("#lib/api/generated/oidcs.generated.remote.js", () => ({
  getLinkedIdentities: () =>
    state.unread ??
    remoteQuery(() => ({
      identities: state.identities,
      relayNeedsPasskey: state.relayNeedsPasskey,
    })),
  unlinkIdentity: vi.fn(),
}));

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getProvidersInfo: () => remoteQuery(() => ({ providers: state.providers })),
}));

vi.mock("#lib/navigation/hard-navigate.js", () => ({
  hardNavigate: (url: string) => state.hardNavigate(url),
}));

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import LinkedOidcIdentities from "./LinkedOidcIdentities.svelte";

async function openPicker() {
  await render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 1 } });
  await page.getByRole("button", { name: "Link an account" }).click();
}

describe("LinkedOidcIdentities", () => {
  beforeEach(() => {
    state.hardNavigate.mockClear();
    state.relayNeedsPasskey = false;
    state.identities = [];
    state.providers = [{ id: ACME, name: "Acme ID" }, ...relayChoices];
  });

  const relayButton = (name: string) =>
    page.getByRole("button", { name: `${name} via Nocturne Relay`, exact: true });

  it("disables each Nocturne Relay choice for an owner without a passkey and says why once", async () => {
    state.relayNeedsPasskey = true;

    await openPicker();

    await expect.element(relayButton("GitHub")).toBeDisabled();
    await expect.element(relayButton("Discord")).toBeDisabled();
    await expect
      .element(
        page.getByText(
          "You own a site. Add a passkey before you link a sign-in through Nocturne Relay."
        )
      )
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Acme ID", exact: true })).toBeEnabled();
  });

  it("ties each disabled Nocturne Relay choice to the reason it is disabled", async () => {
    state.relayNeedsPasskey = true;

    await openPicker();

    const reason = page.getByText("Add a passkey before you link", { exact: false });
    const id = (await reason.element()).id;
    expect(id).not.toBe("");
    await expect.element(relayButton("GitHub")).toHaveAttribute("aria-describedby", id);
    await expect
      .element(page.getByRole("button", { name: "Acme ID", exact: true }))
      .not.toHaveAttribute("aria-describedby");
  });

  it("disables each Nocturne Relay choice while the plan is in its grace period and says why", async () => {
    state.providers = [
      { id: ACME, name: "Acme ID" },
      ...relayChoices.map((c) => ({ ...c, admitsOnlyKnownAccounts: true })),
    ];

    await openPicker();

    await expect.element(relayButton("GitHub")).toBeDisabled();
    await expect.element(relayButton("Discord")).toBeDisabled();
    await expect.element(page.getByText("grace period", { exact: false })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Acme ID", exact: true })).toBeEnabled();
  });

  it("links through the upstream of the Nocturne Relay choice picked", async () => {
    await openPicker();

    await relayButton("Discord").click();

    expect(state.hardNavigate).toHaveBeenCalledOnce();
    const address = new URL(state.hardNavigate.mock.calls[0][0], "https://site.example");
    expect(address.pathname).toBe("/api/auth/oidc/link");
    expect(Object.fromEntries(address.searchParams)).toEqual({
      provider: RELAY,
      upstream: "discord",
      returnUrl: "/settings/account",
    });
  });

  it("offers each upstream Nocturne Relay offers as its own choice when nothing stops the link", async () => {
    await openPicker();

    await expect.element(relayButton("GitHub")).toBeEnabled();
    await expect.element(relayButton("Discord")).toBeEnabled();
    await expect
      .element(page.getByText("Add a passkey before you link", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("names a relay link by its upstream and offers that upstream again when the link stopped working", async () => {
    state.identities = [
      {
        id: "a",
        providerId: RELAY,
        providerName: "GitHub",
        isNocturneRelay: true,
        upstreamProvider: "github",
        needsRelink: true,
      },
    ];

    await openPicker();

    await expect.element(page.getByText("via Nocturne Relay").first()).toBeVisible();
    await expect.element(page.getByText("Link again", { exact: true })).toBeVisible();
    await expect.element(relayButton("GitHub")).toBeEnabled();
  });

  it("after a relay link through one upstream, still offers the others", async () => {
    state.identities = [
      {
        id: "a",
        providerId: RELAY,
        providerName: "GitHub",
        isNocturneRelay: true,
        upstreamProvider: "github",
      },
    ];

    await openPicker();

    await expect.element(relayButton("Discord")).toBeEnabled();
    await expect.element(page.getByRole("button", { name: "Acme ID", exact: true })).toBeEnabled();
    expect(relayButton("GitHub").elements()).toHaveLength(0);
  });

  it("keeps offering the relay's own chooser, when it lists no upstreams, after a relay link", async () => {
    state.providers = [{ id: RELAY, name: "Nocturne Relay", isNocturneRelay: true }];
    state.identities = [
      {
        id: "a",
        providerId: RELAY,
        providerName: "GitHub",
        isNocturneRelay: true,
        upstreamProvider: "github",
      },
    ];

    await openPicker();

    await expect
      .element(page.getByRole("button", { name: "Nocturne Relay", exact: true }))
      .toBeEnabled();
  });

  it("does not offer a provider that holds one account once it is linked", async () => {
    state.identities = [{ id: "a", providerId: ACME, providerName: "Acme ID" }];

    await openPicker();

    await expect.element(relayButton("GitHub")).toBeEnabled();
    expect(page.getByRole("button", { name: "Acme ID", exact: true }).elements()).toHaveLength(0);
  });

  it("keeps the sign-in method an owner needs beside the relay and says why", async () => {
    state.identities = [
      {
        id: "a",
        providerId: ACME,
        providerName: "Acme ID",
        keptForOwnerSignIn: true,
      },
    ];
    await render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 2 } });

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
      await render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await expect.element(page.getByText("octocat")).toBeVisible();
      await expect.element(page.getByText("member@example.com")).toBeVisible();
      expect(page.getByTestId("linked-login-name").elements()).toHaveLength(1);
    });

    it("labels a display name as a name, so it does not read as the account's login", async () => {
      await render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await expect
        .element(page.getByTestId("linked-display-name"))
        .toMatchTextContent("Name: Mona Lisa");
      expect(page.getByTestId("linked-display-name").elements()).toHaveLength(1);
    });

    it("names the account to remove", async () => {
      await render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await page.getByRole("button").nth(1).click();

      await expect
        .element(page.getByText("remove the GitHub sign-in method for octocat?"))
        .toBeVisible();
    });

    it("tells a GitHub sign-in through Nocturne Relay apart from the direct one, in its remove button and dialog", async () => {
      state.identities = [
        ...state.identities,
        {
          id: "identity-4",
          providerId: RELAY,
          providerName: "GitHub",
          isNocturneRelay: true,
          upstreamProvider: "github",
          loginName: "hubot",
        },
      ];
      await render(LinkedOidcIdentities, { primaryAuthFactorCount: 2 });

      await expect
        .element(page.getByRole("button", { name: "Remove GitHub", exact: true }))
        .toBeVisible();
      await page.getByRole("button", { name: "Remove GitHub via Nocturne Relay" }).click();

      await expect
        .element(
          page.getByText("remove the GitHub via Nocturne Relay sign-in method for hubot?", {
            exact: false,
          })
        )
        .toBeVisible();
      await expect
        .element(page.getByText("You will no longer be able to sign in with this sign-in method."))
        .toBeVisible();
    });
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    state.unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    state.unread = pendingQuery();
    await render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 1 } });

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("No linked sign-in methods").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    state.unread = remoteQueryError(new Error("no answer"));
    await render(LinkedOidcIdentities, { props: { primaryAuthFactorCount: 1 } });

    await expect
      .element(
        page.getByText("Could not load the linked sign-in methods. Reload the page to try again.")
      )
      .toBeVisible();
    expect(page.getByText("No linked sign-in methods").elements()).toHaveLength(0);
  });
});
