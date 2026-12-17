import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/oidcs.generated.remote.js", () => ({
  getLinkedIdentities: () =>
    remoteQuery(() => ({
      identities: [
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
      ],
    })),
  unlinkIdentity: vi.fn(),
}));
vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getProvidersInfo: () => remoteQuery(() => ({ providers: [] })),
}));

import LinkedOidcIdentities from "./LinkedOidcIdentities.svelte";

describe("LinkedOidcIdentities", () => {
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
