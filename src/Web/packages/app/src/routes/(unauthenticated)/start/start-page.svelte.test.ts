import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { error } from "@sveltejs/kit";
import { page } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";

const mocks = vi.hoisted(() => ({
  refresh: vi.fn(),
  hardNavigate: vi.fn(),
  slugValid: true,
  redeem: vi.fn(),
  tenantInviteOptions: vi.fn(),
  tenantInviteComplete: vi.fn(),
  setAuthCookies: vi.fn(),
  startRegistration: vi.fn(),
}));

const live = $state({ info: undefined as unknown, error: undefined as unknown });

vi.mock("#lib/navigation/hard-navigate.js", () => ({ hardNavigate: mocks.hardNavigate }));

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  ConfirmationBackground: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getEngineHost: () => ({ ready: true, booting: null }),
}));

vi.mock("@simplewebauthn/browser", () => ({ startRegistration: mocks.startRegistration }));

vi.mock("#lib/api/generated/tenantCreationInvites.generated.remote.js", () => ({
  getInfo: () =>
    remoteQuery(() => (live.error === undefined ? live.info : undefined), {
      error: () => live.error,
      refresh: () => mocks.refresh(),
    }),
  validateSlug: () =>
    remoteQuery(() =>
      mocks.slugValid ? { isValid: true } : { isValid: false, message: "This name is reserved" }
    ),
  redeem: (arg: unknown) => remoteCommand(mocks.redeem)(arg),
}));

vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  tenantInviteOptions: (arg: unknown) => remoteCommand(mocks.tenantInviteOptions)(arg),
  tenantInviteComplete: (arg: unknown) => remoteCommand(mocks.tenantInviteComplete)(arg),
  loginComplete: vi.fn(),
}));

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getOidcProviders: () => remoteQuery(() => ({ enabled: false, providers: [] })),
  setAuthCookies: (arg: unknown) => remoteCommand(mocks.setAuthCookies)(arg),
}));

import StartPage from "./+page@.svelte";

function invite(signedIn = false) {
  return {
    invite: {
      baseDomain: "example.org",
      invitedByName: "Rhys",
      expiresAt: new Date("2026-12-01T00:00:00Z"),
    },
    signedIn,
    viewerName: signedIn ? "Sam Taylor" : undefined,
  };
}

async function chooseAddress(slug = "sam-taylor", name = "Sam's glucose") {
  await browserPage.getByRole("button", { name: "Start" }).click();
  await browserPage.getByRole("textbox", { name: "", exact: false }).first().fill(slug);
  await browserPage.getByLabelText("Site name").fill(name);
  await expect.element(browserPage.getByText("This address is available.")).toBeVisible();
}

describe("invite start page", () => {
  beforeEach(() => {
    page.url = new URL("https://example.org/start?token=abc");
    live.info = invite();
    live.error = undefined;
    mocks.slugValid = true;
    for (const fn of [
      mocks.refresh,
      mocks.hardNavigate,
      mocks.redeem,
      mocks.tenantInviteOptions,
      mocks.tenantInviteComplete,
      mocks.setAuthCookies,
      mocks.startRegistration,
    ]) {
      fn.mockReset();
    }
    mocks.setAuthCookies.mockResolvedValue({ success: true });
  });

  it("says the link is unusable when it carries no code", async () => {
    page.url = new URL("https://example.org/start");
    await render(StartPage);

    await expect.element(browserPage.getByText("You cannot use this link")).toBeVisible();
    await expect
      .element(browserPage.getByText("The link has no invite code. Check the link that you got."))
      .toBeVisible();
  });

  it("shows the server's reason for an unusable link", async () => {
    try {
      error(400, "This invite link has expired.");
    } catch (refusal) {
      live.error = refusal;
    }
    await render(StartPage);

    await expect.element(browserPage.getByText("This invite link has expired.")).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Try again" }).elements()).toHaveLength(0);
  });

  it.each([
    ["the API is down", { status: 503, body: { message: "Service Unavailable" } }],
    ["the network drops", new TypeError("Failed to fetch")],
  ])("offers the same link again when %s", async (_name, failure) => {
    live.error = failure;
    mocks.refresh.mockImplementation(async () => {
      live.error = undefined;
    });
    await render(StartPage);

    await expect
      .element(
        browserPage.getByText(
          "Nocturne could not check the invite link. Wait a minute and try again."
        )
      )
      .toBeVisible();
    expect(browserPage.getByText("You cannot use this link").elements()).toHaveLength(0);
    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(browserPage.getByText("Rhys invited you")).toBeVisible();
  });

  it("welcomes the invitee, names the inviter, and discloses administrator access", async () => {
    await render(StartPage);

    await expect.element(browserPage.getByText("Rhys invited you")).toBeVisible();
    await expect
      .element(browserPage.getByRole("heading", { level: 1 }))
      .toMatchTextContent("Make your own Nocturne site.");
    await expect
      .element(
        browserPage.getByText("The administrators of this server can open your site for support.", {
          exact: false,
        })
      )
      .toBeVisible();
  });

  it("does not move on from the address step until the address is available and the site has a name", async () => {
    mocks.slugValid = false;
    await render(StartPage);

    await browserPage.getByRole("button", { name: "Start" }).click();
    await browserPage.getByRole("textbox").first().fill("admin");
    await browserPage.getByLabelText("Site name").fill("Sam's glucose");

    await expect.element(browserPage.getByText("This name is reserved")).toBeVisible();
    await expect.element(browserPage.getByRole("button", { name: "Next" })).toBeDisabled();
  });

  it("shows the address in each place it is used while it is typed", async () => {
    await render(StartPage);

    await chooseAddress();

    await expect.element(browserPage.getByText("Where you use this address")).toBeVisible();
    await expect
      .element(browserPage.getByText("sam-taylor", { exact: true }).first())
      .toBeVisible();
  });

  it("says before the first step that a visitor who signs in only through Nocturne Relay adds a passkey first", async () => {
    live.info = { ...invite(true), viewerNeedsPasskey: true };
    await render(StartPage);

    await expect.element(browserPage.getByTestId("needs-passkey-welcome")).toBeVisible();
    await expect.element(browserPage.getByRole("button", { name: "Start" })).toBeDisabled();
    expect(mocks.redeem).not.toHaveBeenCalled();
  });

  it("makes the site for a signed-in visitor and ends on its address", async () => {
    live.info = invite(true);
    mocks.redeem.mockResolvedValue({
      slug: "sam-taylor",
      displayName: "Sam's glucose",
      address: "https://sam-taylor.example.org",
    });
    await render(StartPage);

    await chooseAddress();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await expect
      .element(browserPage.getByText("You are signed in as", { exact: false }))
      .toBeVisible();
    await browserPage.getByRole("button", { name: "Make my site" }).click();

    await vi.waitFor(() =>
      expect(mocks.redeem).toHaveBeenCalledWith({
        token: "abc",
        request: { slug: "sam-taylor", siteName: "Sam's glucose" },
      })
    );
    await expect
      .element(browserPage.getByText("Your site is ready.", { exact: false }))
      .toBeVisible();
    await expect
      .element(browserPage.getByText("https://sam-taylor.example.org", { exact: true }))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("img", { name: "QR code of your site address" }))
      .toBeVisible();
    // The link of a plan was for the address before this one.
    await expect
      .element(browserPage.getByText("open its link again from the guide", { exact: false }))
      .toBeVisible();
  });

  it("makes the account with a passkey, then shows the recovery codes, then the address", async () => {
    mocks.tenantInviteOptions.mockResolvedValue({ options: "{}", challengeToken: "challenge" });
    mocks.startRegistration.mockResolvedValue({ id: "credential" });
    mocks.tenantInviteComplete.mockResolvedValue({
      success: true,
      recoveryCodes: ["AAAA-BBBB", "CCCC-DDDD"],
      accessToken: "access",
      tenant: {
        slug: "sam-taylor",
        displayName: "Sam's glucose",
        address: "https://sam-taylor.example.org",
      },
    });
    await render(StartPage);

    await chooseAddress();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await browserPage.getByLabelText("Display name").fill("Sam Taylor");
    await browserPage.getByLabelText("Username").fill("sam");
    await browserPage.getByRole("button", { name: "Create account with passkey" }).click();

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
    expect(mocks.tenantInviteOptions).toHaveBeenCalledWith(
      expect.objectContaining({
        token: "abc",
        slug: "sam-taylor",
        siteName: "Sam's glucose",
        username: "sam",
        displayName: "Sam Taylor",
      })
    );
    expect(mocks.tenantInviteComplete).toHaveBeenCalledWith(
      expect.objectContaining({
        challengeToken: "challenge",
        attestationResponseJson: JSON.stringify({ id: "credential" }),
      })
    );
    expect(mocks.setAuthCookies).toHaveBeenCalled();

    await browserPage.getByText("I wrote down my recovery codes").click();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await expect
      .element(browserPage.getByText("https://sam-taylor.example.org", { exact: true }))
      .toBeVisible();
  });

  async function createAccountWithPasskey(complete: Record<string, unknown>) {
    mocks.tenantInviteOptions.mockResolvedValue({ options: "{}", challengeToken: "challenge" });
    mocks.startRegistration.mockResolvedValue({ id: "credential" });
    mocks.tenantInviteComplete.mockResolvedValue({
      success: true,
      accessToken: "access",
      ...complete,
    });
    await render(StartPage);

    await chooseAddress();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await browserPage.getByLabelText("Display name").fill("Sam Taylor");
    await browserPage.getByLabelText("Username").fill("sam");
    await browserPage.getByRole("button", { name: "Create account with passkey" }).click();
  }

  const NO_SITE = { recoveryCodes: ["AAAA-BBBB"], tenantRefusal: "This name is already taken" };

  async function saveCodes() {
    await expect
      .element(browserPage.getByText("We made your account, but not your site.", { exact: false }))
      .toBeVisible();
    await browserPage.getByText("I wrote down my recovery codes").click();
    await browserPage.getByRole("button", { name: "Next" }).click();
  }

  it("keeps the new account signed in and returns to the address when the site could not be made", async () => {
    mocks.refresh.mockImplementation(async () => {
      live.info = invite(true);
    });
    mocks.redeem.mockResolvedValue({ address: "https://sam-t.example.org" });
    await createAccountWithPasskey(NO_SITE);
    await saveCodes();

    await expect
      .element(browserPage.getByText("Select your address.", { exact: false }))
      .toBeVisible();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await browserPage.getByRole("button", { name: "Make my site" }).click();
    await expect
      .element(browserPage.getByText("Your site is ready.", { exact: false }))
      .toBeVisible();
  });

  it("offers a new start, and no action that needs a session, to an account with no session and no site", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });
    await createAccountWithPasskey(NO_SITE);
    expect(browserPage.getByTestId("lost-account").elements()).toHaveLength(0);
    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
    await saveCodes();

    await expect
      .element(browserPage.getByTestId("lost-account"))
      .toMatchTextContent("Allow cookies for example.org in your browser.");
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
    expect(browserPage.getByRole("button", { name: "Next" }).elements()).toHaveLength(0);
    expect(browserPage.getByRole("button", { name: "Make my site" }).elements()).toHaveLength(0);

    await browserPage.getByRole("button", { name: "Start again" }).click();
    expect(mocks.hardNavigate).toHaveBeenCalledExactlyOnceWith("/start?token=abc");
  });

  it("goes on when validating the session failed but the browser holds it", async () => {
    mocks.setAuthCookies.mockRejectedValue(new Error("network"));
    mocks.refresh.mockImplementation(async () => {
      live.info = invite(true);
    });
    await createAccountWithPasskey(NO_SITE);
    await saveCodes();

    await expect
      .element(browserPage.getByText("Select your address.", { exact: false }))
      .toBeVisible();
  });

  it("offers the read again when an outage hides whether the browser is signed in", async () => {
    mocks.refresh.mockImplementation(async () => {
      live.error = { status: 503, body: { message: "Service Unavailable" } };
      throw live.error;
    });
    await createAccountWithPasskey(NO_SITE);
    await saveCodes();
    const retry = browserPage.getByRole("button", { name: "Try again" });
    await expect.element(retry).toBeVisible();

    mocks.refresh.mockImplementation(async () => {
      live.info = invite(true);
      live.error = undefined;
    });
    await retry.click();

    await expect
      .element(browserPage.getByText("Select your address.", { exact: false }))
      .toBeVisible();
  });

  it("shows the address of a site that was made, whether or not the browser holds the session", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });
    await createAccountWithPasskey({
      recoveryCodes: ["AAAA-BBBB"],
      tenant: { slug: "sam-taylor", address: "https://sam-taylor.example.org" },
    });
    await browserPage.getByText("I wrote down my recovery codes").click();
    await browserPage.getByRole("button", { name: "Next" }).click();

    await expect
      .element(browserPage.getByText("Your site is ready.", { exact: false }))
      .toBeVisible();
    expect(mocks.refresh).not.toHaveBeenCalled();
  });

  it("does not move on when the new account's session does not validate and no recovery codes were issued", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });

    await createAccountWithPasskey({
      tenant: { slug: "sam-taylor", address: "https://sam-taylor.example.org" },
    });

    await expect.element(browserPage.getByText("Could not sign you in. Try again.")).toBeVisible();
    await expect
      .element(browserPage.getByText("I wrote down my recovery codes"))
      .not.toBeInTheDocument();
  });

  it("still shows the recovery codes when the new account's session does not validate", async () => {
    mocks.setAuthCookies.mockResolvedValue({ success: false });

    await createAccountWithPasskey({
      recoveryCodes: ["AAAA-BBBB"],
      tenant: { slug: "sam-taylor", address: "https://sam-taylor.example.org" },
    });

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
  });

  it("still shows the recovery codes when validating the new account's session fails", async () => {
    mocks.setAuthCookies.mockRejectedValue(new Error("network"));

    await createAccountWithPasskey({
      recoveryCodes: ["AAAA-BBBB"],
      tenant: { slug: "sam-taylor", address: "https://sam-taylor.example.org" },
    });

    await expect.element(browserPage.getByText("AAAA-BBBB")).toBeVisible();
  });

  it("reports a passkey ceremony that failed", async () => {
    mocks.tenantInviteOptions.mockImplementation(async () =>
      error(400, "This username is reserved")
    );
    await render(StartPage);

    await chooseAddress();
    await browserPage.getByRole("button", { name: "Next" }).click();
    await browserPage.getByLabelText("Display name").fill("Sam Taylor");
    await browserPage.getByLabelText("Username").fill("admin");
    await browserPage.getByRole("button", { name: "Create account with passkey" }).click();

    await expect.element(browserPage.getByRole("alert").first()).toBeVisible();
    expect(mocks.tenantInviteComplete).not.toHaveBeenCalled();
  });

  it("marks the current step where the step names are hidden, with forced colors", async () => {
    const original = [window.innerWidth, window.innerHeight] as const;
    await browserPage.viewport(414, 1800);
    try {
      await render(StartPage);
      const start = browserPage.getByRole("button", { name: "Start" });
      await expect.element(start).toBeVisible();
      const second = document.querySelectorAll<HTMLElement>("ol > li")[1];
      await expect.element(second).not.toHaveAttribute("aria-current");

      const marked = await markedBy(second.querySelector("span")!, async () => {
        await start.click();
        await expect.element(second).toHaveAttribute("aria-current", "step");
      });

      expect(marked).toBeGreaterThan(0.2);
    } finally {
      await browserPage.viewport(...original);
    }
  });
});
