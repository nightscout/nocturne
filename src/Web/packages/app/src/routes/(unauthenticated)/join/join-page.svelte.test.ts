import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const mocks = vi.hoisted(() => ({
  refresh: vi.fn(),
  inviteOptions: vi.fn(),
  inviteComplete: vi.fn(),
  setAuthCookies: vi.fn(),
  startRegistration: vi.fn(),
}));

const live = $state({ info: undefined as unknown, error: undefined as unknown });

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  ConfirmationBackground: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getEngineHost: () => ({ ready: true, booting: null }),
}));

vi.mock("@simplewebauthn/browser", () => ({ startRegistration: mocks.startRegistration }));

vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () => ({
  getInviteInfo: () =>
    remoteQuery(() => (live.error === undefined ? live.info : undefined), {
      error: () => live.error,
      refresh: () => mocks.refresh(),
    }),
  acceptInvite: vi.fn(),
}));

vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  inviteOptions: (arg: unknown) => remoteCommand(mocks.inviteOptions)(arg),
  inviteComplete: (arg: unknown) => remoteCommand(mocks.inviteComplete)(arg),
  loginComplete: vi.fn(),
}));

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getOidcProviders: () => remoteQuery(() => ({ enabled: false, providers: [] })),
  setAuthCookies: (arg: unknown) => remoteCommand(mocks.setAuthCookies)(arg),
}));

import JoinPage from "./+page.svelte";

async function registerWithPasskey(complete: Record<string, unknown>) {
  mocks.inviteOptions.mockResolvedValue({ options: "{}", challengeToken: "challenge" });
  mocks.startRegistration.mockResolvedValue({ id: "credential" });
  mocks.inviteComplete.mockResolvedValue({ success: true, accessToken: "access", ...complete });
  await render(JoinPage);

  await browserPage.getByLabelText("Display name").fill("Sam Taylor");
  await browserPage.getByLabelText("Username").fill("sam");
  await browserPage.getByRole("button", { name: "Create account with passkey" }).click();
}

describe("invite join page", () => {
  beforeEach(() => {
    page.url = new URL("https://example.org/join?token=abc");
    live.info = { grantsAccess: true, tenantName: "Sam's glucose", createdByName: "Rhys" };
    live.error = undefined;
    for (const fn of [
      mocks.refresh,
      mocks.inviteOptions,
      mocks.inviteComplete,
      mocks.setAuthCookies,
      mocks.startRegistration,
    ]) {
      fn.mockReset();
    }
    mocks.setAuthCookies.mockResolvedValue({ success: true });
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  it("makes the account with a passkey, validates the session without sending tokens, then shows the recovery codes", async () => {
    await registerWithPasskey({ recoveryCodes: ["AAAA-BBBB"] });

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
    expect(mocks.setAuthCookies).toHaveBeenCalledExactlyOnceWith(undefined);
  });

  it("refuses a registration whose session does not validate and no recovery codes were issued, and does not advance", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });

    await registerWithPasskey({});

    await expect.element(browserPage.getByText("Could not sign you in. Try again.")).toBeVisible();
    await expect.element(browserPage.getByText("You are in")).not.toBeInTheDocument();
  });

  it("still shows the recovery codes when the session does not validate", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });

    await registerWithPasskey({ recoveryCodes: ["AAAA-BBBB"] });

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
  });

  it("still shows the recovery codes when validating the session fails", async () => {
    mocks.setAuthCookies.mockRejectedValue(new Error("network"));

    await registerWithPasskey({ recoveryCodes: ["AAAA-BBBB"] });

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
  });

  it("does not advance when validating the session fails and no recovery codes were issued", async () => {
    mocks.setAuthCookies.mockRejectedValue(new Error("network"));

    await registerWithPasskey({});

    await expect.element(browserPage.getByRole("alert").first()).toBeVisible();
    await expect.element(browserPage.getByText("You are in")).not.toBeInTheDocument();
  });

  it("says why a person removed since cannot use the invite, with no accept control", async () => {
    live.info = {
      grantsAccess: true,
      tenantName: "Sam's glucose",
      viewer: {
        subjectId: "11111111-1111-1111-1111-111111111111",
        isMember: false,
        wasRemovedSince: true,
      },
    };
    await render(JoinPage);

    await expect
      .element(
        browserPage.getByText(
          "You were removed from this site after this invite was made. To join, you need a new invite."
        )
      )
      .toBeVisible();
    expect(browserPage.getByRole("button").elements()).toHaveLength(0);
  });

  it("shows the API's reason for an invite that it refuses, and offers no second try", async () => {
    live.error = { status: 400, body: { message: "This invite has expired." } };
    await render(JoinPage);

    await expect.element(browserPage.getByText("Invite unavailable")).toBeVisible();
    await expect.element(browserPage.getByText("This invite has expired.")).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Try again" }).elements()).toHaveLength(0);
  });

  it("says in its own words that the maker can no longer give the access", async () => {
    live.error = {
      status: 400,
      body: { message: "English", code: "member_invite_maker_may_not_give" },
    };
    await render(JoinPage);

    await expect
      .element(
        browserPage.getByText(
          "The person who made this invite can no longer give this access. To join, you need a new invite."
        )
      )
      .toBeVisible();
  });

  it.each([
    ["the API is down", { status: 503, body: { message: "Service Unavailable" } }],
    ["the network drops", new TypeError("Failed to fetch")],
  ])("offers the same link again when %s", async (_name, failure) => {
    live.error = failure;
    mocks.refresh.mockImplementation(async () => {
      live.error = undefined;
    });
    await render(JoinPage);

    await expect
      .element(
        browserPage.getByText(
          "Nocturne could not check the invite link. Wait a minute and try again."
        )
      )
      .toBeVisible();
    expect(
      browserPage.getByText("This invite link is invalid or has expired.").elements()
    ).toHaveLength(0);
    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(browserPage.getByText("Join Nocturne")).toBeVisible();
  });

  it("keeps the retry on screen, not usable twice at once, while it waits for the answer", async () => {
    live.error = new TypeError("Failed to fetch");
    let answer = () => {};
    mocks.refresh.mockImplementation(() => new Promise<void>((resolve) => (answer = resolve)));
    await render(JoinPage);
    const retry = browserPage.getByRole("button", { name: "Try again" });

    await retry.click();
    await expect.element(retry).toBeDisabled();
    answer();

    await expect.element(retry).toBeEnabled();
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
  });

  it("offers the retry again after one that failed too", async () => {
    live.error = new TypeError("Failed to fetch");
    mocks.refresh.mockRejectedValue(new TypeError("Failed to fetch"));
    await render(JoinPage);
    const retry = browserPage.getByRole("button", { name: "Try again" });

    await retry.click();
    await vi.waitFor(() => expect(mocks.refresh).toHaveBeenCalledTimes(1));

    await expect.element(retry).toBeEnabled();
  });
});
