import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { flushSync } from "svelte";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({ url: null! as URL, shallow: null as { url: URL } | null }));

const navigation = vi.hoisted(() => ({
  replaceState: vi.fn((_url: string, _state: unknown) => {}),
}));

vi.mock("$app/state", async () => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  const live = reactiveFields({
    url: new URL("https://acme.nocturne.example/settings/account"),
    shallow: null as { url: URL } | null,
  });
  for (const name of ["url", "shallow"] as const)
    Object.defineProperty(state, name, {
      get: () => live[name],
      set: (value) => Object.assign(live, { [name]: value }),
    });
  return {
    page: {
      get url() {
        return live.url;
      },
      get shallow() {
        return live.shallow;
      },
      state: {},
      data: { tenantless: true },
    },
  };
});
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  ...navigation,
}));
vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  registerOptions: vi.fn(),
  registerComplete: vi.fn(),
  removeCredential: vi.fn(),
  regenerateRecoveryCodes: vi.fn(),
  getRecoveryStatus: () =>
    remoteQuery(() => ({ hasCodes: true, remainingCodes: 5, totalCodes: 10 })),
  listCredentials: () =>
    remoteQuery(() => ({
      primaryAuthFactorCount: 3,
      credentials: [
        { id: "old-passkey", label: "Lost phone" },
        { id: "new-passkey", label: "alex's passkey" },
      ],
    })),
}));
vi.mock("#lib/api/generated/totps.generated.remote.js", () => ({
  setup: vi.fn(),
  verifySetup: vi.fn(),
  removeCredential: vi.fn(),
  listCredentials: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/generated/oidcs.generated.remote.js", () => ({
  unlinkIdentity: vi.fn(),
  getLinkedIdentities: () =>
    remoteQuery(() => ({
      identities: [
        { id: "old-identity", providerId: "p1", providerName: "Old provider" },
        { id: "new-identity", providerId: "p2", providerName: "New provider" },
      ],
    })),
}));
vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getProvidersInfo: () => remoteQuery(() => ({ providers: [] })),
}));
vi.mock(
  "#lib/components/settings/ActiveSessions.svelte",
  () => import("#lib/test-stubs/Empty.test-stub.svelte")
);
vi.mock(
  "#lib/components/settings/TrustedDevices.svelte",
  () => import("#lib/test-stubs/Empty.test-stub.svelte")
);
vi.mock(
  "#lib/components/account/UserProfileCard.svelte",
  () => import("#lib/test-stubs/Empty.test-stub.svelte")
);
vi.mock(
  "#lib/components/account/TotpSetupDialog.svelte",
  () => import("#lib/test-stubs/Empty.test-stub.svelte")
);

import AccountPage from "./+page.svelte";

async function visit(search: string) {
  state.url = new URL(`https://acme.nocturne.example/settings/account${search}`);
  return render(AccountPage, { data: { user: { name: "alex" } } } as never);
}

describe("Account settings after a recovery", () => {
  beforeEach(() => {
    navigation.replaceState.mockClear();
    state.shallow = null;
  });

  it("shows no notice on an ordinary visit", async () => {
    await visit("");

    await expect.element(page.getByText("Passkeys", { exact: true })).toBeInTheDocument();
    await expect.element(page.getByTestId("recovered-notice")).not.toBeInTheDocument();
    await expect.element(page.getByText("Added just now")).not.toBeInTheDocument();
  });

  it("shows the notice and marks the passkey just added, and only that one", async () => {
    await visit("?recovered=1&credentialId=new-passkey");

    await expect.element(page.getByTestId("recovered-notice")).toBeInTheDocument();
    await expect.element(page.getByText("You are back in your account.")).toBeInTheDocument();
    await expect.element(page.getByText("is marked", { exact: false })).toBeInTheDocument();
    await expect.element(page.getByText("Added just now", { exact: true })).toBeInTheDocument();
    expect(page.getByText("Added just now", { exact: true }).elements()).toHaveLength(1);
    await expect.element(page.getByText("alex's passkey")).toBeInTheDocument();
    const marked = page.getByText("alex's passkey").element().closest("p");
    expect(marked?.textContent).toContain("Added just now");
    const older = page.getByText("Lost phone", { exact: true }).element().closest("p");
    expect(older?.textContent).not.toContain("Added just now");
  });

  it("marks the identity a provider recovery linked", async () => {
    await visit("?recovered=1&linkedIdentity=new-identity");

    await expect.element(page.getByTestId("recovered-notice")).toBeInTheDocument();
    await expect.element(page.getByText("Check your sign-in methods.")).toBeInTheDocument();
    await expect.element(page.getByText("is marked", { exact: false })).not.toBeInTheDocument();
    await expect.element(page.getByText("New provider")).toBeInTheDocument();
    const marked = page.getByText("New provider").element().closest("p");
    expect(marked?.textContent).toContain("Added just now");
    const older = page.getByText("Old provider", { exact: true }).element().closest("p");
    expect(older?.textContent).not.toContain("Added just now");
  });

  it("shows the notice with no mark when the id matches nothing", async () => {
    await visit("?recovered=1&credentialId=unknown");

    await expect.element(page.getByTestId("recovered-notice")).toBeInTheDocument();
    await expect.element(page.getByText("Lost phone", { exact: true })).toBeInTheDocument();
    await expect.element(page.getByText("Added just now", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Check your sign-in methods.")).toBeInTheDocument();
    await expect.element(page.getByText("You are back in your account.")).not.toBeInTheDocument();
    await expect.element(page.getByText("is marked", { exact: false })).not.toBeInTheDocument();
  });

  it("shows only the neutral notice for a bare recovered parameter", async () => {
    await visit("?recovered=1");

    await expect.element(page.getByText("Check your sign-in methods.")).toBeInTheDocument();
    await expect.element(page.getByText("You are back in your account.")).not.toBeInTheDocument();
  });

  it("strips the recovery parameters from the address bar", async () => {
    await visit("?recovered=1&credentialId=new-passkey");

    await vi.waitFor(() => expect(navigation.replaceState).toHaveBeenCalled());
    expect(navigation.replaceState.mock.calls[0][0]).toBe("/settings/account");
  });

  it("lets the person dismiss the notice, and keeps every method", async () => {
    await visit("?recovered=1&credentialId=new-passkey");

    await page.getByRole("button", { name: "Dismiss" }).click();

    await expect.element(page.getByTestId("recovered-notice")).not.toBeInTheDocument();
    await expect.element(page.getByText("Lost phone", { exact: true })).toBeInTheDocument();
    await expect.element(page.getByText("alex's passkey")).toBeInTheDocument();
  });
});

describe("Account settings on the return from linking a provider", () => {
  beforeEach(() => {
    navigation.replaceState.mockClear();
    state.shallow = null;
  });

  it.each([
    ["success", "Account linked successfully."],
    ["already", "This account was already linked."],
  ])("says the outcome %s once, and drops only its parameter", async (linked, text) => {
    await visit(`?linked=${linked}&tab=security#providers`);

    await expect.element(page.getByText(text)).toBeInTheDocument();
    expect(navigation.replaceState).toHaveBeenCalledExactlyOnceWith(
      "/settings/account?tab=security#providers",
      {}
    );
  });

  it.each(["?linked=success", "?recovered=1"])(
    "says nothing on Back, when the address no longer shows %s",
    async (search) => {
      state.shallow = { url: new URL("https://acme.nocturne.example/settings/account") };
      await visit(search);

      await expect.element(page.getByText("Passkeys", { exact: true })).toBeInTheDocument();
      expect(page.getByText("Account linked successfully.").elements()).toHaveLength(0);
      expect(page.getByTestId("recovered-notice").elements()).toHaveLength(0);
      expect(navigation.replaceState).not.toHaveBeenCalled();
    }
  );

  it("does not say it again after a reload of the page data", async () => {
    await visit("?linked=success");
    await expect.element(page.getByText("Account linked successfully.")).toBeInTheDocument();
    await expect
      .element(page.getByText("Account linked successfully."), { timeout: 6000 })
      .not.toBeInTheDocument();

    state.url = new URL(state.url.href);
    flushSync();

    expect(page.getByText("Account linked successfully.").elements()).toHaveLength(0);
  });
});
