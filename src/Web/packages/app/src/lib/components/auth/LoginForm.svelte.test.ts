import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { page as appState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { LastSignIn } from "./last-sign-in";

/**
 * On a tenantless host every passkey, authenticator and recovery-code control is hidden, because
 * each is checked against a resolved tenant's members. That leaves the identity providers as the
 * only thing that can sign anyone in, so these pin that the provider buttons actually render there
 * — and that the page says what to do when there are none.
 */

interface StubProvider {
  id: string;
  name: string;
  icon?: string;
  buttonColor?: string;
  isNocturneRelay?: boolean;
  upstream?: string;
  besideDirect?: boolean;
}

let providers: StubProvider[] = [];
let providersLoading = false;
const pending = $state({ authenticator: 0, recovery: 0 });

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", async () => ({
  getOidcProviders: () =>
    remoteQuery(() => ({ enabled: providers.length > 0, providers }), {
      loading: () => providersLoading,
    }),
  setAuthCookies: remoteCommand(() => signIn.setAuthCookies()),
  signInWithAuthenticator: {
    get pending() {
      return pending.authenticator;
    },
    get result() {
      return signIn.authenticatorResult;
    },
    enhance: (callback: unknown) => {
      signIn.authenticatorEnhance = callback as typeof signIn.authenticatorEnhance;
      return {};
    },
    fields: (await import("#lib/test-stubs/remote-resource.js")).remoteFormFields(),
  },
  signInWithRecoveryCode: {
    get pending() {
      return pending.recovery;
    },
    get result() {
      return signIn.recoveryResult;
    },
    enhance: (callback: unknown) => {
      signIn.recoveryEnhance = callback as typeof signIn.recoveryEnhance;
      return {};
    },
    fields: (await import("#lib/test-stubs/remote-resource.js")).remoteFormFields(),
  },
}));

let trustedDeviceDays = 30;

vi.mock("#lib/api/generated/totps.generated.remote.js", () => ({
  getTrustedDevicePolicy: () => remoteQuery(() => ({ days: trustedDeviceDays })),
}));

vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  discoverableLoginOptions: remoteCommand(() => undefined),
  loginOptions: remoteCommand(() => undefined),
  loginComplete: remoteCommand((request) => signIn.loginComplete(request)),
}));

const signIn = vi.hoisted(() => {
  const state = {
    result: {} as Record<string, unknown>,
    loginComplete: vi.fn(async (_request: unknown) => state.result),
    setAuthCookies: vi.fn(async (): Promise<unknown> => ({ success: true })),
    goToReturnUrl: vi.fn(async (_url: string, _options?: unknown) => {}),
    invalidateAll: vi.fn(async () => {}),
    invalidate: vi.fn(async (_key: string) => {}),
    goto: vi.fn(async (_url: string, _options?: unknown) => {}),
    hardNavigate: vi.fn((_url: string) => {}),
    beforeNavigate: undefined as
      | undefined
      | ((navigation: {
          type: string;
          willUnload: boolean;
          to: { url: URL };
          cancel: () => void;
        }) => void),
    authenticatorEnhance: undefined as
      | undefined
      | ((args: { submit: () => Submitted }) => Promise<void>),
    recoveryEnhance: undefined as
      | undefined
      | ((args: { submit: () => Submitted }) => Promise<void>),
    recoveryResult: undefined as undefined | { enrolment: string },
    authenticatorResult: { recoveryCodes: [] as string[] },
    autofillAvailable: false,
    beforeAssertion: undefined as undefined | ((conditional: boolean) => Promise<void>),
  };
  return state;
});

vi.mock("./passkey-login", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./passkey-login")>()),
  runPasskeyAssertion: async (
    _options: unknown,
    submit: (assertion: {
      assertionResponseJson: string;
      challengeToken: string;
    }) => Promise<unknown>,
    conditional = false
  ) => {
    await signIn.beforeAssertion?.(conditional);
    return submit({ assertionResponseJson: "{}", challengeToken: "login-token" });
  },
  offerPasskeyInAutofill: async (assertion: () => Promise<unknown>) =>
    signIn.autofillAvailable ? assertion() : null,
}));
vi.mock("#lib/navigation/hard-navigate.js", () => ({
  hardNavigate: (url: string) => signIn.hardNavigate(url),
}));
vi.mock("#lib/navigation/return-url.js", () => ({
  goToReturnUrl: (url: string, options?: unknown) => signIn.goToReturnUrl(url, options),
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidateAll: () => signIn.invalidateAll(),
  invalidate: (key: string) => signIn.invalidate(key),
  goto: (url: string, options?: unknown) => signIn.goto(url, options),
  beforeNavigate: (guard: NonNullable<typeof signIn.beforeNavigate>) =>
    (signIn.beforeNavigate = guard),
}));

import LoginForm from "./LoginForm.svelte";
import ConfirmIdentityDialog from "./ConfirmIdentityDialog.svelte";
import LateSignInDialog from "./LateSignInDialog.svelte";
import { confirmIdentity } from "./confirm-identity.svelte";
import { lateSignIn } from "./late-sign-in.svelte";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

/** What a remote form's `submit()` answers inside `enhance`. */
type Submitted = Promise<boolean> & { updates: () => Promise<boolean> };

/** A submission that answers `answer`, recording whether the form took over SvelteKit's refresh. */
function submission(answer: Promise<boolean>) {
  const updates = vi.fn(() => answer);
  return {
    submitted: Object.assign(answer, { updates }) as Submitted,
    updates,
  };
}

/** The layout server load puts the parsed hint cookie here; the form only reads it. */
function setLastSignIn(hint: LastSignIn | null) {
  appState.data = { lastSignIn: hint };
}

/** The visible sign-in buttons, in the order they are rendered. */
async function buttonOrder(): Promise<string[]> {
  const buttons = await page.getByRole("button").elements();
  return buttons.map((b) => b.textContent?.replace(/\s+/g, " ").trim() ?? "");
}

beforeEach(() => {
  signIn.authenticatorResult = { recoveryCodes: [] };
  signIn.autofillAvailable = false;
  signIn.beforeAssertion = undefined;
});

afterEach(() => {
  confirmIdentity.settle(false);
  while (lateSignIn.recoveryCodes.length > 0) lateSignIn.dismiss();
  lateSignIn.dismissRecoveryEnrolment();
});

/**
 * Opens the sign-in prompt over the real form; `asked` answers as the caller that opened it would
 * hear.
 */
async function openSignInDialog() {
  await render(ConfirmIdentityDialog);
  const asked = confirmIdentity.request();
  const settled = vi.fn();
  void asked.then(settled);
  return { asked, settled };
}

describe("LoginForm on a tenantless host", () => {
  beforeEach(() => {
    providers = [];
    providersLoading = false;
    setLastSignIn(null);
  });

  it("renders a provider sign-in button when a provider is available", async () => {
    providers = [{ id: "provider-1", name: "Example SSO" }];

    await render(LoginForm, { props: { tenantless: true } });

    // The only sign-in affordance the tenantless page can offer.
    await expect
      .element(page.getByRole("button", { name: "Sign in with Example SSO" }))
      .toBeVisible();
  });

  it("tells the visitor where to sign in when no provider is available", async () => {
    providers = [];

    await render(LoginForm, { props: { tenantless: true } });

    await expect.element(page.getByText("Open your tenant's address to sign in.")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: /^Sign in with/ }))
      .not.toBeInTheDocument();
  });
});

describe("LoginForm with each upstream of Nocturne Relay as a choice", () => {
  const RELAY = "7c1d2e3f-0000-4000-8000-000000000002";

  beforeEach(() => {
    providersLoading = false;
    setLastSignIn(null);
    signIn.hardNavigate.mockClear();
    providers = [
      { id: "direct-github", name: "GitHub" },
      { id: RELAY, name: "GitHub", isNocturneRelay: true, upstream: "github", besideDirect: true },
      { id: RELAY, name: "Discord", isNocturneRelay: true, upstream: "discord" },
    ];
  });

  it("signs in through the upstream the button names", async () => {
    await render(LoginForm, { props: { tenantless: true } });

    await page.getByRole("button", { name: "Sign in with Discord" }).click();

    expect(signIn.hardNavigate).toHaveBeenCalledOnce();
    const address = new URL(signIn.hardNavigate.mock.calls[0][0], "https://site.example");
    expect(address.pathname).toBe("/api/auth/oidc/login");
    expect(Object.fromEntries(address.searchParams)).toEqual({
      provider: RELAY,
      upstream: "discord",
    });
  });

  it("says a choice goes through Nocturne Relay only beside a direct provider of the same name", async () => {
    await render(LoginForm, { props: { tenantless: true } });

    await expect
      .element(page.getByRole("button", { name: "Sign in with GitHub", exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Sign in with GitHub via Nocturne Relay" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Sign in with Discord", exact: true }))
      .toBeVisible();
  });
});

/**
 * The form leads with whichever method last worked, so somebody who signs in with an identity
 * provider is not shown the passkey button first on every visit. The hint is a cookie the API
 * writes next to the session cookies; the layout load parses it into page data.
 */
describe("LoginForm ordering by last-used method", () => {
  const GOOGLE = "2f6a4c9e-1d3b-4a58-9f27-8c0b5e6d1a44";
  const GITHUB = "9b1c33d0-77aa-4e12-b0d5-0c4f2a91e775";

  beforeEach(() => {
    providersLoading = false;
    providers = [
      { id: GOOGLE, name: "Google" },
      { id: GITHUB, name: "GitHub" },
    ];
    setLastSignIn(null);
  });

  it("leads with the passkey button when nothing has been used yet", async () => {
    await render(LoginForm, { props: {} });

    const order = await buttonOrder();
    expect(order[0]).toBe("Sign in with passkey");
    expect(order.indexOf("Sign in with Google")).toBeGreaterThan(
      order.indexOf("Sign in with username")
    );
    await expect.element(page.getByText("Last used")).not.toBeInTheDocument();
  });

  it("leads with the provider that last worked, and says so", async () => {
    setLastSignIn({ method: "oidc", providerId: GITHUB });

    await render(LoginForm, { props: {} });

    const order = await buttonOrder();
    expect(order[0]).toBe("Sign in with GitHub Last used");
    // Ahead of the other provider and ahead of both passkey controls.
    expect(order.indexOf("Sign in with Google")).toBeGreaterThan(0);
    expect(order.indexOf("Sign in with passkey")).toBeGreaterThan(0);

    // One badge, on one button.
    await expect.element(page.getByText("Last used")).toBeVisible();
    expect(order.filter((label) => label.includes("Last used"))).toHaveLength(1);
  });

  it("badges the passkey button when that is what last worked", async () => {
    setLastSignIn({ method: "passkey", providerId: null });

    await render(LoginForm, { props: {} });

    const order = await buttonOrder();
    expect(order[0]).toBe("Sign in with passkey Last used");
    expect(order.filter((label) => label.includes("Last used"))).toHaveLength(1);
  });

  it("keeps the operator's provider order when the hint names none of them", async () => {
    setLastSignIn({ method: "oidc", providerId: "00000000-0000-0000-0000-000000000000" });

    await render(LoginForm, { props: {} });

    const order = await buttonOrder();
    expect(order[0]).toBe("Sign in with passkey");
    expect(order.indexOf("Sign in with Google")).toBeLessThan(order.indexOf("Sign in with GitHub"));
  });

  it("badges the provider on a tenantless host too", async () => {
    setLastSignIn({ method: "oidc", providerId: GITHUB });

    await render(LoginForm, { props: { tenantless: true } });

    const order = await buttonOrder();
    expect(order[0]).toBe("Sign in with GitHub Last used");
    // Nothing tenant-scoped is offered here, so the badge has to survive on its own.
    expect(order).not.toContain("Sign in with passkey");
  });
});

/**
 * An identity-provider sign-in for an account with an authenticator lands back on the login page
 * with a step-up token, and the form must open on the code entry rather than the sign-in buttons.
 */
describe("LoginForm after an identity provider asks for the authenticator code", () => {
  beforeEach(() => {
    providersLoading = false;
    providers = [{ id: "provider-1", name: "Example SSO" }];
    trustedDeviceDays = 30;
    setLastSignIn(null);
  });

  it("offers to trust the device, off until the visitor selects it", async () => {
    await render(LoginForm, { props: { pendingStepUpToken: "step-up-token" } });

    const trust = page.getByRole("checkbox", { name: "Trust this device for 30 days" });
    await expect.element(trust).toBeVisible();
    await expect.element(trust).not.toBeChecked();
  });

  it("names the one day when the instance trusts a device for one day", async () => {
    trustedDeviceDays = 1;

    await render(LoginForm, { props: { pendingStepUpToken: "step-up-token" } });

    await expect
      .element(page.getByRole("checkbox", { name: "Trust this device for 1 day" }))
      .toBeVisible();
  });

  it("does not offer to trust the device when the instance turned that off", async () => {
    trustedDeviceDays = 0;

    await render(LoginForm, { props: { pendingStepUpToken: "step-up-token" } });

    await expect.element(page.getByText("Authenticator code")).toBeVisible();
    await expect.element(page.getByRole("checkbox")).not.toBeInTheDocument();
  });

  it.each([false, true])("opens on the code entry (tenantless: %s)", async (tenantless) => {
    await render(LoginForm, { props: { tenantless, pendingStepUpToken: "step-up-token" } });

    await expect.element(page.getByText("Authenticator code")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: /^Sign in with/ }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText(/checked against one\s+tenant/)).not.toBeInTheDocument();
    expect(document.querySelector<HTMLInputElement>('input[name="stepUpToken"]')?.value).toBe(
      "step-up-token"
    );
  });

  it("opens on the sign-in buttons without a token", async () => {
    await render(LoginForm, { props: {} });

    await expect
      .element(page.getByRole("button", { name: "Sign in with Example SSO" }))
      .toBeVisible();
    await expect.element(page.getByText("Authenticator code")).not.toBeInTheDocument();
  });

  describe("once the code is accepted", () => {
    beforeEach(() => {
      signIn.goToReturnUrl.mockClear();
      signIn.invalidateAll.mockClear();
      signIn.invalidate.mockClear();
    });

    it("goes to the return address itself, in place of the refresh SvelteKit would make", async () => {
      await render(LoginForm, {
        props: { pendingStepUpToken: "step-up-token", returnUrl: "/reports" },
      });
      await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
      const { submitted, updates } = submission(Promise.resolve(true));

      await signIn.authenticatorEnhance!({ submit: () => submitted });

      expect(updates).toHaveBeenCalledExactlyOnceWith();
      expect(signIn.goToReturnUrl).toHaveBeenCalledExactlyOnceWith("/reports", {
        refreshAll: true,
      });
      expect(signIn.invalidate).not.toHaveBeenCalled();
    });

    it("hands a dialog's sign-in back after refreshing the page data, without navigating", async () => {
      const onSuccess = vi.fn();
      await render(LoginForm, {
        props: { pendingStepUpToken: "step-up-token", onSuccess },
      });
      await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
      const { submitted } = submission(Promise.resolve(true));

      await signIn.authenticatorEnhance!({ submit: () => submitted });

      expect(signIn.invalidateAll).toHaveBeenCalled();
      expect(onSuccess).toHaveBeenCalledOnce();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    });

    it("stays busy until the caller's onSuccess settles", async () => {
      let finish!: () => void;
      const onSuccess = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)));
      const onBusyChange = vi.fn();
      await render(LoginForm, {
        props: { pendingStepUpToken: "step-up-token", onSuccess, onBusyChange },
      });
      await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
      const { submitted } = submission(Promise.resolve(true));
      const entered = signIn.authenticatorEnhance!({ submit: () => submitted });

      await vi.waitFor(() => expect(onSuccess).toHaveBeenCalled());
      await vi.waitFor(() => expect(onBusyChange.mock.calls.at(-1)?.[0]).toBe(true));
      await new Promise((resolve) => setTimeout(resolve, 0));
      expect(onBusyChange.mock.calls.at(-1)?.[0]).toBe(true);

      finish();
      await entered;
      await vi.waitFor(() => expect(onBusyChange.mock.calls.at(-1)?.[0]).toBe(false));
    });
  });
});

/**
 * A passkey sign-in for a member who has never held recovery codes answers with their first set,
 * which the API shows nowhere else, so the form keeps them on screen until they are saved.
 */
describe("LoginForm after a passkey sign-in that issued the first recovery codes", () => {
  beforeEach(() => {
    providersLoading = false;
    providers = [];
    setLastSignIn(null);
    signIn.goToReturnUrl.mockClear();
    signIn.invalidateAll.mockClear();
    signIn.loginComplete.mockClear();
    signIn.setAuthCookies.mockReset();
    signIn.setAuthCookies.mockImplementation(async () => ({ success: true }));
  });

  it("asks for the first codes, since it shows them", async () => {
    signIn.result = { success: true, accessToken: "t" };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await vi.waitFor(() =>
      expect(signIn.loginComplete).toHaveBeenCalledWith(
        expect.objectContaining({ showsRecoveryCodes: true })
      )
    );
  });

  it("shows the codes and moves on only once they are saved", async () => {
    signIn.result = {
      success: true,
      accessToken: "t",
      recoveryCodes: ["AAAAA-BBBBB", "CCCCC-DDDDD"],
    };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    await expect.element(page.getByText("CCCCC-DDDDD")).toBeVisible();
    const next = page.getByRole("button", { name: "Continue" });
    await expect.element(next).toBeDisabled();
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    expect(signIn.invalidateAll).not.toHaveBeenCalled();

    await page.getByRole("checkbox").click();
    await next.click();

    await vi.waitFor(() =>
      expect(signIn.goToReturnUrl).toHaveBeenCalledWith("/reports", { refreshAll: true })
    );
  });

  it("refreshes the page data before handing a dialog's sign-in back, once the codes are saved", async () => {
    signIn.result = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };
    const onSuccess = vi.fn();
    await render(LoginForm, { props: { onSuccess } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    expect(onSuccess).not.toHaveBeenCalled();

    await page.getByRole("checkbox").click();
    await page.getByRole("button", { name: "Continue" }).click();

    await vi.waitFor(() => expect(onSuccess).toHaveBeenCalled());
    expect(signIn.invalidateAll).toHaveBeenCalled();
  });

  it("still shows the codes when the session cookies could not be set, since they are stored and shown nowhere else", async () => {
    signIn.setAuthCookies.mockRejectedValue(new Error("network"));
    signIn.result = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    expect(signIn.setAuthCookies).toHaveBeenCalled();
    await expect.element(page.getByText(/sign-in failed/i)).not.toBeInTheDocument();
  });

  it("still shows the codes when the session does not validate, since they are stored and shown nowhere else", async () => {
    signIn.setAuthCookies.mockResolvedValue({ success: false });
    signIn.result = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    await expect
      .element(page.getByText("Could not sign you in. Try again."))
      .not.toBeInTheDocument();
  });

  it("does not report a sign-in as made when the session does not validate and no codes were issued", async () => {
    signIn.setAuthCookies.mockResolvedValue({ success: false });
    signIn.result = { success: true, accessToken: "t" };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await expect.element(page.getByText("Could not sign you in. Try again.")).toBeVisible();
    expect(signIn.setAuthCookies).toHaveBeenCalledExactlyOnceWith();
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    expect(signIn.invalidateAll).not.toHaveBeenCalled();
  });

  it("keeps the sign-in dialog open while the codes are on screen", async () => {
    signIn.result = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };
    const { settled } = await openSignInDialog();
    await expect.element(page.getByRole("button", { name: "Close" })).toBeVisible();

    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();

    await expect.element(page.getByRole("button", { name: "Close" })).not.toBeInTheDocument();
    await userEvent.keyboard("{Escape}");
    await userEvent.click(document.querySelector('[data-slot="dialog-overlay"]')!, {
      position: { x: 5, y: 5 },
    });
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    expect(settled).not.toHaveBeenCalled();
  });

  it("moves straight on when the sign-in issued no codes", async () => {
    signIn.result = { success: true, accessToken: "t" };
    await render(LoginForm, { props: { returnUrl: "/reports" } });

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await vi.waitFor(() =>
      expect(signIn.goToReturnUrl).toHaveBeenCalledWith("/reports", { refreshAll: true })
    );
    await expect.element(page.getByText("Recovery codes")).not.toBeInTheDocument();
  });

  it("hands codes it has not saved yet to the shell when the form unmounts", async () => {
    signIn.result = {
      success: true,
      accessToken: "t",
      recoveryCodes: ["AAAAA-BBBBB"],
    };
    signIn.invalidate.mockClear();
    const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();

    form.unmount();

    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);
    await vi.waitFor(() => expect(signIn.invalidate).toHaveBeenCalledWith(SHELL_DATA_KEY));
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
  });

  it("hands nothing to the shell once the person chose to leave the codes behind", async () => {
    signIn.result = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };
    const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    const cancel = vi.fn();

    signIn.beforeNavigate?.({
      type: "link",
      willUnload: false,
      to: { url: new URL("/terms", window.location.href) },
      cancel,
    });
    expect(cancel).toHaveBeenCalledOnce();
    await page.getByRole("button", { name: "Leave", exact: true }).click();
    await vi.waitFor(() => expect(signIn.goto).toHaveBeenCalled());
    form.unmount();

    expect(lateSignIn.recoveryCodes).toEqual([]);
  });

  it("hands nothing to the shell once the codes are saved", async () => {
    signIn.result = {
      success: true,
      accessToken: "t",
      recoveryCodes: ["AAAAA-BBBBB"],
    };
    const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await page.getByRole("checkbox").click();
    await page.getByRole("button", { name: "Continue" }).click();
    await vi.waitFor(() => expect(signIn.goToReturnUrl).toHaveBeenCalled());

    form.unmount();

    expect(lateSignIn.recoveryCodes).toEqual([]);
  });
});

/**
 * The authenticator step that completes a passkey sign-in answers a member who has never held
 * recovery codes with their first set, which the API shows nowhere else.
 */
describe("LoginForm after an authenticator sign-in that issued the first recovery codes", () => {
  beforeEach(() => {
    providersLoading = false;
    providers = [];
    setLastSignIn(null);
    signIn.goToReturnUrl.mockClear();
    signIn.invalidate.mockClear();
    signIn.authenticatorResult = { recoveryCodes: ["AAAAA-BBBBB", "CCCCC-DDDDD"] };
  });

  it("shows the codes and moves on only once they are saved", async () => {
    await render(LoginForm, {
      props: { pendingStepUpToken: "step-up-token", returnUrl: "/reports" },
    });
    await expect.element(page.getByTestId("authenticator-step")).toBeVisible();

    await signIn.authenticatorEnhance!({
      submit: () => submission(Promise.resolve(true)).submitted,
    });

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    await expect.element(page.getByText("CCCCC-DDDDD")).toBeVisible();
    const next = page.getByRole("button", { name: "Continue" });
    await expect.element(next).toBeDisabled();
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();

    await page.getByRole("checkbox").click();
    await next.click();

    await vi.waitFor(() =>
      expect(signIn.goToReturnUrl).toHaveBeenCalledWith("/reports", { refreshAll: true })
    );
  });

  it("hands codes it has not saved yet to the shell when the form unmounts", async () => {
    const form = await render(LoginForm, { props: { pendingStepUpToken: "step-up-token" } });
    await signIn.authenticatorEnhance!({
      submit: () => submission(Promise.resolve(true)).submitted,
    });
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();

    form.unmount();

    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB", "CCCCC-DDDDD"]);
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
  });

  it("hands the codes to the shell when the answer comes after the form closed", async () => {
    let release!: (value: boolean) => void;
    const answer = new Promise<boolean>((resolve) => (release = resolve));
    const form = await render(LoginForm, { props: { pendingStepUpToken: "step-up-token" } });
    await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
    const entered = signIn.authenticatorEnhance!({ submit: () => submission(answer).submitted });

    form.unmount();
    release(true);
    await entered;

    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB", "CCCCC-DDDDD"]);
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    expect(signIn.invalidate).toHaveBeenCalledWith(SHELL_DATA_KEY);
  });
});

/**
 * A spent recovery code holds a recovery session, which allows only an enrolment. The server
 * answers an enhanced submit with the enrolment address, and the form goes there only while it is
 * on screen. A late answer waits in the shell as a link, because the code cannot be used again.
 */
describe("LoginForm after a recovery code is accepted", () => {
  const ENROLMENT = "/auth/recovery/passkey?username=alex";

  beforeEach(() => {
    providersLoading = false;
    providers = [];
    setLastSignIn(null);
    signIn.goto.mockClear();
    signIn.goToReturnUrl.mockClear();
    signIn.invalidate.mockClear();
    signIn.invalidateAll.mockClear();
    signIn.recoveryResult = { enrolment: ENROLMENT };
  });

  async function openRecoveryForm(props: Record<string, unknown> = {}) {
    const form = await render(LoginForm, { props });
    await page.getByRole("button", { name: "Use a recovery code" }).click();
    await expect.element(page.getByRole("button", { name: "Verify recovery code" })).toBeVisible();
    return form;
  }

  it("goes to the enrolment page itself, in place of the refresh SvelteKit would make", async () => {
    await openRecoveryForm({ returnUrl: "/reports" });
    const { submitted, updates } = submission(Promise.resolve(true));

    await signIn.recoveryEnhance!({ submit: () => submitted });

    expect(updates).toHaveBeenCalledExactlyOnceWith();
    expect(signIn.goto).toHaveBeenCalledExactlyOnceWith(ENROLMENT, undefined);
    expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    expect(signIn.invalidate).not.toHaveBeenCalled();
    expect(signIn.invalidateAll).not.toHaveBeenCalled();
  });

  it("does not tell a dialog that the person signed in, since a recovery session is no sign-in", async () => {
    const onSuccess = vi.fn();
    await openRecoveryForm({ onSuccess });
    const { submitted } = submission(Promise.resolve(true));

    await signIn.recoveryEnhance!({ submit: () => submitted });

    expect(onSuccess).not.toHaveBeenCalled();
    expect(signIn.goto).toHaveBeenCalledExactlyOnceWith(ENROLMENT, undefined);
  });

  it("closes the confirm dialog unanswered when a code accepted inside it goes to the enrolment page", async () => {
    await render(ConfirmIdentityDialog);
    const asked = confirmIdentity.request();
    await page.getByRole("button", { name: "Use a recovery code" }).click();
    const { submitted } = submission(Promise.resolve(true));

    await signIn.recoveryEnhance!({ submit: () => submitted });

    await expect(asked).resolves.toBe(false);
    await expect.element(page.getByText("Confirm it is you")).not.toBeInTheDocument();
    expect(signIn.goto).toHaveBeenCalledExactlyOnceWith(ENROLMENT, undefined);
    expect(signIn.invalidateAll).not.toHaveBeenCalled();
  });

  it("moves nowhere when the code is refused", async () => {
    await openRecoveryForm();
    const { submitted } = submission(Promise.resolve(false));

    await signIn.recoveryEnhance!({ submit: () => submitted });

    expect(signIn.goto).not.toHaveBeenCalled();
    expect(lateSignIn.recoveryEnrolment).toBeNull();
  });

  it("starts no navigation once the form has closed, and the shell offers the enrolment link", async () => {
    let accept!: (value: boolean) => void;
    const answer = new Promise<boolean>((resolve) => (accept = resolve));
    const onSuccess = vi.fn();
    await render(LateSignInDialog);
    const form = await openRecoveryForm({ onSuccess });
    const { submitted, updates } = submission(answer);
    const pending = signIn.recoveryEnhance!({ submit: () => submitted });

    form.unmount();
    accept(true);
    await pending;

    expect(updates).toHaveBeenCalledExactlyOnceWith();
    expect(signIn.goto).not.toHaveBeenCalled();
    expect(signIn.invalidate).not.toHaveBeenCalled();
    expect(onSuccess).not.toHaveBeenCalled();
    await expect
      .element(page.getByRole("link", { name: "Create a passkey" }))
      .toHaveAttribute("href", ENROLMENT);

    document.addEventListener("click", (event) => event.preventDefault(), {
      capture: true,
      once: true,
    });
    await page.getByRole("link", { name: "Create a passkey" }).click();
    expect(lateSignIn.recoveryEnrolment).toBeNull();
  });
});

/**
 * A code the person submitted inside the confirm dialog is checked by the server whether or not the
 * dialog is still open, so the form says it is busy for as long as the remote form is pending.
 */
describe("LoginForm telling its dialog a code is being checked", () => {
  beforeEach(() => {
    providersLoading = false;
    providers = [];
    setLastSignIn(null);
    pending.authenticator = 0;
    pending.recovery = 0;
    signIn.recoveryResult = {
      enrolment: "/auth/recovery/passkey?username=alex",
    };
  });

  function lastBusy(onBusyChange: ReturnType<typeof vi.fn>) {
    return onBusyChange.mock.calls.at(-1)?.[0];
  }

  /**
   * Runs the form's enhance callback as SvelteKit's remote form does: the form counts as pending
   * from the submit until the whole callback returns, so the step that finishes the sign-in after
   * the server answers is inside it.
   */
  function submitThrough(kind: "authenticator" | "recovery", submitted: Submitted) {
    const enhance =
      kind === "authenticator" ? signIn.authenticatorEnhance! : signIn.recoveryEnhance!;
    pending[kind]++;
    return enhance({ submit: () => submitted }).finally(() => {
      pending[kind]--;
    });
  }

  async function renderCodeForm(kind: "authenticator" | "recovery") {
    const onBusyChange = vi.fn();
    await render(LoginForm, {
      props:
        kind === "authenticator"
          ? { pendingStepUpToken: "step-up-token", onBusyChange }
          : { onBusyChange },
    });
    if (kind === "recovery") {
      await page.getByRole("button", { name: "Use a recovery code" }).click();
    }
    await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(false));
    return onBusyChange;
  }

  it.each([
    { kind: "authenticator", answered: true },
    { kind: "authenticator", answered: false },
    { kind: "recovery", answered: true },
    { kind: "recovery", answered: false },
  ] as const)(
    "is busy while the $kind code is checked, and not once it is $answered",
    async ({ kind, answered }) => {
      const onBusyChange = await renderCodeForm(kind);
      let answer!: (value: boolean) => void;
      const { submitted } = submission(new Promise<boolean>((resolve) => (answer = resolve)));

      const finished = submitThrough(kind, submitted);
      await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(true));
      answer(answered);
      await finished;

      await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(false));
    }
  );

  it.each(["authenticator", "recovery"] as const)(
    "stays busy after the %s code is accepted until the page has moved on",
    async (kind) => {
      const onBusyChange = await renderCodeForm(kind);
      let moveOn!: () => void;
      const moving = new Promise<void>((resolve) => (moveOn = resolve));
      const navigation = kind === "authenticator" ? signIn.goToReturnUrl : signIn.goto;
      navigation.mockClear();
      navigation.mockImplementationOnce(() => moving);

      const finished = submitThrough(kind, submission(Promise.resolve(true)).submitted);
      await vi.waitFor(() => expect(navigation).toHaveBeenCalled());
      expect(lastBusy(onBusyChange)).toBe(true);
      moveOn();
      await finished;

      await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(false));
    }
  );

  it("is not busy when the code form is idle", async () => {
    const onBusyChange = vi.fn();
    await render(LoginForm, {
      props: { pendingStepUpToken: "step-up-token", onBusyChange },
    });
    await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
    expect(onBusyChange).not.toHaveBeenCalledWith(true);
  });
});

/**
 * The request a passkey sign-in makes finishes whether or not the form is still on screen, and its
 * first recovery codes are shown nowhere else. A dialog holding the form therefore cannot be closed
 * from the moment the sign-in starts until it ends without codes or the codes are saved.
 */
describe("LoginForm telling its dialog a passkey sign-in is in flight", () => {
  const RESULT_WITH_CODES = { success: true, accessToken: "t", recoveryCodes: ["AAAAA-BBBBB"] };

  function hold<T>() {
    let release!: (value: T) => void;
    let fail!: (reason: unknown) => void;
    const promise = new Promise<T>((resolve, reject) => {
      release = resolve;
      fail = reject;
    });
    return { promise, release, fail };
  }

  afterEach(() => {
    vi.restoreAllMocks();
  });

  function lastBusy(onBusyChange: ReturnType<typeof vi.fn>) {
    return onBusyChange.mock.calls.at(-1)?.[0];
  }

  /** Lets a close that the presses caused reach the caller before it is checked for. */
  async function nextMacrotask() {
    await new Promise((resolve) => setTimeout(resolve, 0));
  }

  async function expectCannotClose(settled: ReturnType<typeof vi.fn>) {
    await expect.element(page.getByRole("button", { name: "Close" })).not.toBeInTheDocument();
    await userEvent.keyboard("{Escape}");
    // The press that follows a click inside the dialog is not read as outside it, so it takes two.
    for (let press = 0; press < 2; press++) {
      await userEvent.click(document.querySelector('[data-slot="dialog-overlay"]')!, {
        position: { x: 5, y: 5 },
      });
    }
    await nextMacrotask();
    await expect.element(page.getByText("Confirm it is you")).toBeVisible();
    expect(settled).not.toHaveBeenCalled();
  }

  beforeEach(() => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    providersLoading = false;
    providers = [];
    setLastSignIn(null);
    signIn.result = {};
    signIn.goToReturnUrl.mockClear();
    signIn.invalidateAll.mockClear();
    signIn.loginComplete.mockReset();
    signIn.loginComplete.mockImplementation(async () => signIn.result);
    signIn.setAuthCookies.mockReset();
    signIn.setAuthCookies.mockImplementation(async () => ({ success: true }));
  });

  it("cannot be closed while login/complete is in flight, and shows the codes it answers with", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const { settled } = await openSignInDialog();
    await expect.element(page.getByRole("button", { name: "Close" })).toBeVisible();

    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

    await expectCannotClose(settled);

    request.release(RESULT_WITH_CODES);

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    await expectCannotClose(settled);
  });

  it("cannot be closed while the passkey ceremony is waiting on the person", async () => {
    const ceremony = hold<void>();
    signIn.beforeAssertion = () => ceremony.promise;
    signIn.result = RESULT_WITH_CODES;
    const { settled } = await openSignInDialog();

    await page.getByRole("button", { name: "Sign in with passkey" }).click();

    await expectCannotClose(settled);
    expect(signIn.loginComplete).not.toHaveBeenCalled();

    ceremony.release();
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
  });

  it("cannot be closed while the session cookies are being set", async () => {
    const cookies = hold<unknown>();
    signIn.setAuthCookies.mockImplementation(() => cookies.promise);
    signIn.result = RESULT_WITH_CODES;
    const { settled } = await openSignInDialog();

    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.setAuthCookies).toHaveBeenCalled());

    await expectCannotClose(settled);

    cookies.release({ success: true });
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
  });

  it("cannot be closed while the page data refreshes, refreshes it once, and tells the caller the person signed in", async () => {
    const refresh = hold<void>();
    signIn.invalidateAll.mockImplementationOnce(() => refresh.promise);
    signIn.result = { success: true, accessToken: "t" };
    const { asked, settled } = await openSignInDialog();

    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.invalidateAll).toHaveBeenCalled());

    await expectCannotClose(settled);

    refresh.release();
    await expect(asked).resolves.toBe(true);
    expect(signIn.invalidateAll).toHaveBeenCalledOnce();
  });

  it("can be closed again when the sign-in is refused", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const { asked } = await openSignInDialog();
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());
    await expect.element(page.getByRole("button", { name: "Close" })).not.toBeInTheDocument();

    request.release({ success: false });

    await expect.element(page.getByText("Could not sign you in. Try again.")).toBeVisible();
    await page.getByRole("button", { name: "Close" }).click();
    await expect(asked).resolves.toBe(false);
  });

  it("can be closed again when the request fails", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const { asked } = await openSignInDialog();
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());
    await expect.element(page.getByRole("button", { name: "Close" })).not.toBeInTheDocument();

    request.fail(new Error("network"));

    await expect.element(page.getByRole("button", { name: "Close" })).toBeVisible();
    await page.getByRole("button", { name: "Close" }).click();
    await expect(asked).resolves.toBe(false);
  });

  it("reports not busy once a sign-in that issued no codes has handed back to the caller", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const onBusyChange = vi.fn();
    const onSuccess = vi.fn();
    const form = await render(LoginForm, { props: { onBusyChange, onSuccess } });
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(true));

    request.release({ success: true, accessToken: "t" });

    await vi.waitFor(() => expect(onSuccess).toHaveBeenCalled());
    await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(false));
    form.unmount();
  });

  it("reports not busy when the form unmounts with a sign-in in flight", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const onBusyChange = vi.fn();
    const form = await render(LoginForm, { props: { onBusyChange } });
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(true));

    form.unmount();

    expect(lastBusy(onBusyChange)).toBe(false);
  });

  describe("when the form is destroyed before a passkey result lands", () => {
    beforeEach(() => {
      signIn.setAuthCookies.mockClear();
      signIn.goToReturnUrl.mockClear();
      signIn.invalidateAll.mockClear();
      signIn.invalidate.mockClear();
      signIn.goto.mockClear();
    });

    /** No navigation and no full refresh: only the shell's data, which carries the session. */
    function expectOnlyTheShellRefreshed() {
      expect(signIn.invalidate).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
      expect(signIn.invalidateAll).not.toHaveBeenCalled();
      expect(signIn.goto).not.toHaveBeenCalled();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    }

    it("asks for each set of codes that waits to be saved", async () => {
      await lateSignIn.land(["AAAAA-BBBBB"]);
      await lateSignIn.land(["CCCCC-DDDDD"]);
      await render(LateSignInDialog);
      await page.getByRole("checkbox").click();
      await page.getByRole("button", { name: "Continue" }).click();

      await expect.element(page.getByText("CCCCC-DDDDD")).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Continue" })).toBeDisabled();
    });

    it("shows the first recovery codes in the shell's dialog until they are saved", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const onSuccess = vi.fn();
      await render(LateSignInDialog);
      const form = await render(LoginForm, { props: { onSuccess } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({
        success: true,
        accessToken: "t",
        recoveryCodes: ["AAAAA-BBBBB", "CCCCC-DDDDD"],
      });

      await expect.element(page.getByText("Your new recovery codes")).toBeVisible();
      await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
      await expect.element(page.getByText("CCCCC-DDDDD")).toBeVisible();
      expect(page.getByRole("button", { name: "Close" }).elements()).toHaveLength(0);
      expectOnlyTheShellRefreshed();
      expect(onSuccess).not.toHaveBeenCalled();

      // The shell's dialog stays over a navigation in the app, so there is nothing to ask.
      const cancel = vi.fn();
      const to = { url: new URL("/calendar", window.location.href) };
      signIn.beforeNavigate?.({ type: "popstate", willUnload: false, to, cancel });
      expect(cancel).not.toHaveBeenCalled();

      await userEvent.keyboard("{Escape}");
      await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
      await page.getByRole("checkbox").click();
      await page.getByRole("button", { name: "Continue" }).click();

      await expect.element(page.getByText("Your new recovery codes")).not.toBeInTheDocument();
      expect(signIn.goto).not.toHaveBeenCalled();
    });

    it("refreshes only the shell's data when the sign-in issued no codes", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      await render(LateSignInDialog);
      const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({ success: true, accessToken: "t" });

      await vi.waitFor(() => expect(signIn.invalidate).toHaveBeenCalled());
      await nextMacrotask();
      expectOnlyTheShellRefreshed();
      await expect.element(page.getByText("Your new recovery codes")).not.toBeInTheDocument();
    });

    it("refreshes nothing and reports no failure when the sign-in was refused", async () => {
      const failures = vi.spyOn(console, "error");
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({ success: false });

      await nextMacrotask();
      expect(signIn.invalidate).not.toHaveBeenCalled();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
      expect(failures).not.toHaveBeenCalled();
      failures.mockRestore();
    });

    it("starts no navigation and refreshes only the shell's data when the authenticator code lands", async () => {
      const answer = hold<boolean>();
      const form = await render(LoginForm, {
        props: { pendingStepUpToken: "step-up-token", returnUrl: "/reports" },
      });
      await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
      const { submitted, updates } = submission(answer.promise);
      const pending = signIn.authenticatorEnhance!({ submit: () => submitted });

      form.unmount();
      answer.release(true);
      await pending;

      expect(updates).toHaveBeenCalledExactlyOnceWith();
      expectOnlyTheShellRefreshed();
      expect(lateSignIn.recoveryCodes).toEqual([]);
    });

    it("sets the cookies but neither calls onSuccess nor navigates, from the explicit button", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const onSuccess = vi.fn();
      const form = await render(LoginForm, { props: { onSuccess } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({ success: true, accessToken: "t" });

      await vi.waitFor(() => expect(signIn.setAuthCookies).toHaveBeenCalled());
      await nextMacrotask();
      expect(onSuccess).not.toHaveBeenCalled();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    });

    it("does not navigate when there is no onSuccess, from the explicit button", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const form = await render(LoginForm, { props: { returnUrl: "/reports" } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({ success: true, accessToken: "t" });

      await vi.waitFor(() => expect(signIn.setAuthCookies).toHaveBeenCalled());
      await nextMacrotask();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    });

    it("sets the cookies but neither calls onSuccess nor navigates, from the autofill dropdown", async () => {
      signIn.autofillAvailable = true;
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const onSuccess = vi.fn();
      const form = await render(LoginForm, { props: { onSuccess } });
      await page.getByRole("button", { name: "Sign in with username" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      form.unmount();
      request.release({ success: true, accessToken: "t" });

      await vi.waitFor(() => expect(signIn.setAuthCookies).toHaveBeenCalled());
      await nextMacrotask();
      expect(onSuccess).not.toHaveBeenCalled();
      expect(signIn.goToReturnUrl).not.toHaveBeenCalled();
    });

    it("does not call onSuccess when an invalidateAll that was pending finishes after the form is destroyed", async () => {
      signIn.loginComplete.mockImplementation(async () => ({ success: true, accessToken: "t" }));
      const refresh = hold<void>();
      signIn.invalidateAll.mockImplementationOnce(() => refresh.promise);
      const onSuccess = vi.fn();
      const form = await render(LoginForm, { props: { onSuccess } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.invalidateAll).toHaveBeenCalled());

      form.unmount();
      refresh.release();

      await nextMacrotask();
      expect(onSuccess).not.toHaveBeenCalled();
    });

    it("does not call onSuccess when the authenticator code lands after the form is destroyed", async () => {
      const submitted = hold<boolean>();
      const onSuccess = vi.fn();
      const form = await render(LoginForm, {
        props: { pendingStepUpToken: "step-up-token", onSuccess },
      });
      await expect.element(page.getByTestId("authenticator-step")).toBeVisible();
      const pending = signIn.authenticatorEnhance!({
        submit: () => submission(submitted.promise).submitted,
      });

      form.unmount();
      submitted.release(true);
      await pending;

      expect(onSuccess).not.toHaveBeenCalled();
    });

    it("still finishes the sign-in when the form is still there", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const onSuccess = vi.fn();
      await render(LoginForm, { props: { onSuccess } });
      await page.getByRole("button", { name: "Sign in with passkey" }).click();
      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      request.release({ success: true, accessToken: "t" });

      await vi.waitFor(() => expect(onSuccess).toHaveBeenCalledTimes(1));
    });
  });

  it("is not left locked when the dialog is closed from outside and opened again", async () => {
    const request = hold<Record<string, unknown>>();
    signIn.loginComplete.mockImplementation(() => request.promise);
    const { asked } = await openSignInDialog();
    await page.getByRole("button", { name: "Sign in with passkey" }).click();
    await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

    confirmIdentity.settle(false);
    await expect(asked).resolves.toBe(false);
    await expect.element(page.getByText("Confirm it is you")).not.toBeInTheDocument();
    void confirmIdentity.request();
    request.release(RESULT_WITH_CODES);
    await vi.waitFor(() => expect(signIn.setAuthCookies).toHaveBeenCalled());
    await nextMacrotask();

    await expect.element(page.getByRole("button", { name: "Close" })).toBeVisible();
    await userEvent.keyboard("{Escape}");
    await expect.element(page.getByText("Confirm it is you")).not.toBeInTheDocument();
  });

  it("stays locked through an explicit sign-in that aborted the pending autofill ceremony", async () => {
    signIn.autofillAvailable = true;
    const autofill = hold<void>();
    const explicit = hold<void>();
    signIn.beforeAssertion = (conditional) => {
      if (conditional) return autofill.promise;
      const abort = new Error("Ceremony was aborted");
      abort.name = "AbortError";
      autofill.fail(abort);
      return explicit.promise;
    };
    const { settled } = await openSignInDialog();
    await page.getByRole("button", { name: "Sign in with username" }).click();
    await expect.element(page.getByRole("button", { name: "Back" })).toBeEnabled();

    await page.getByPlaceholder("your-username").fill("example-user");
    await page.getByRole("button", { name: "Continue with passkey" }).click();
    await nextMacrotask();

    await expectCannotClose(settled);
    await expect.element(page.getByRole("button", { name: "Back" })).toBeDisabled();

    explicit.release();
    await expect.element(page.getByRole("button", { name: "Close" })).toBeVisible();
  });

  describe("through the browser's autofill dropdown", () => {
    async function openUsernameStep(props: Record<string, unknown>) {
      signIn.autofillAvailable = true;
      const form = await render(LoginForm, { props });
      await page.getByRole("button", { name: "Sign in with username" }).click();
      return form;
    }

    it("is busy while it submits, keeps the form where it is, and shows the codes it receives", async () => {
      const request = hold<Record<string, unknown>>();
      signIn.loginComplete.mockImplementation(() => request.promise);
      const onBusyChange = vi.fn();
      await openUsernameStep({ onBusyChange });

      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());

      await vi.waitFor(() => expect(lastBusy(onBusyChange)).toBe(true));
      await expect.element(page.getByRole("button", { name: "Back" })).toBeDisabled();

      request.release(RESULT_WITH_CODES);

      await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
      expect(lastBusy(onBusyChange)).toBe(true);
    });

    it("is not busy while the dropdown waits for the person to pick a passkey", async () => {
      const ceremony = hold<void>();
      signIn.beforeAssertion = () => ceremony.promise;
      const onBusyChange = vi.fn();

      await openUsernameStep({ onBusyChange });

      await expect.element(page.getByRole("button", { name: "Back" })).toBeEnabled();
      expect(lastBusy(onBusyChange)).toBe(false);
      expect(signIn.loginComplete).not.toHaveBeenCalled();
    });

    it("is not busy once a submit that failed has ended", async () => {
      signIn.loginComplete.mockRejectedValue(new Error("network"));
      const onBusyChange = vi.fn();

      await openUsernameStep({ onBusyChange });

      await vi.waitFor(() => expect(signIn.loginComplete).toHaveBeenCalled());
      await expect.element(page.getByRole("button", { name: "Back" })).toBeEnabled();
      expect(lastBusy(onBusyChange)).toBe(false);
    });
  });
});
