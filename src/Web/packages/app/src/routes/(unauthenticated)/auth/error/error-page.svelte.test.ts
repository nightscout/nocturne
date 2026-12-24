import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  url: new URL("https://acme.nocturne.example/auth/error"),
  emailRecoveryOffered: false,
}));

vi.mock("$app/state", () => ({
  page: {
    get url() {
      return state.url;
    },
    state: {},
    data: {},
  },
}));
vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  getAuthStatus: () => remoteQuery(() => ({ emailRecoveryOffered: state.emailRecoveryOffered })),
}));

import { AuthErrorCode } from "@nocturne/api-client";
import ErrorPage from "./+page.svelte";

async function visit(code: string, flow?: "recovery") {
  state.url = new URL(
    `https://acme.nocturne.example/auth/error?${new URLSearchParams({ error: code, ...(flow ? { flow } : {}) })}`
  );
  return render(ErrorPage);
}

describe("Authentication error page", () => {
  beforeEach(() => {
    state.emailRecoveryOffered = false;
  });

  it.each([
    "identity_already_linked",
    "access_denied",
    "invalid_state",
    "expired_state",
    "a_code_only_the_provider_knows",
    "recovery_session_required",
  ])("offers the way back to the enrol screen for %s refused in a recovery", async (code) => {
    await visit(code, "recovery");

    await expect
      .element(page.getByRole("link", { name: "Back to add a way to sign in" }))
      .toHaveAttribute("href", "/auth/recovery/passkey");
  });

  it.each(["invalid_state", "expired_state", "access_denied"])(
    "does not offer it for %s from an ordinary sign-in",
    async (code) => {
      await visit(code);

      await expect.element(page.getByRole("link", { name: "Try again" })).toBeInTheDocument();
      await expect
        .element(page.getByRole("link", { name: "Back to add a way to sign in" }))
        .not.toBeInTheDocument();
    }
  );

  it("words the description itself and shows no text a link carries", async () => {
    state.url = new URL(
      "https://acme.nocturne.example/auth/error?error=provider_error&description=INJECTED"
    );
    await render(ErrorPage);

    await expect
      .element(page.getByText("The sign-in provider returned an error."))
      .toBeInTheDocument();
    await expect.element(page.getByText("INJECTED")).not.toBeInTheDocument();
  });

  it.each(Object.values(AuthErrorCode))(
    "knows the code %s and does not show the general title",
    async (code) => {
      await visit(code);

      await expect.element(page.getByText(code, { exact: true })).toBeInTheDocument();
      await expect
        .element(page.getByText("Authentication error", { exact: true }))
        .not.toBeInTheDocument();
    }
  );

  it.each([
    ["expired_state", "The time to finish the sign-in ended."],
    ["invalid_provider", "You cannot sign in with this provider now."],
    ["invalid_issuer", "The answer did not come from the sign-in provider that you selected."],
    ["token_exchange_failed", "Nocturne could not complete the sign-in with the provider."],
    ["invalid_id_token", "Nocturne could not verify the answer from the sign-in provider."],
    ["invalid_nonce", "The answer from the sign-in provider does not belong to this sign-in."],
    ["subject_not_found", "The account for this sign-in does not exist."],
    ["link_failed", "Nocturne could not link the provider account."],
  ])("says what went wrong for %s", async (code, sentence) => {
    await visit(code);

    await expect.element(page.getByText(sentence)).toBeInTheDocument();
  });

  it("words a Nocturne Relay error itself", async () => {
    await visit("relay_plan_ended");

    await expect
      .element(page.getByText("The Nocturne Relay plan of this server has ended.", { exact: true }))
      .toBeInTheDocument();
  });

  it("answers a code it does not know with a generic sentence", async () => {
    await visit("a_code_only_the_provider_knows");

    await expect.element(page.getByText("The sign-in did not finish.")).toBeInTheDocument();
  });

  it("shows the code of a known error and no text a link carries as a code", async () => {
    await visit("access_denied");
    await expect.element(page.getByText("access_denied")).toBeInTheDocument();
  });

  it("hides a code it does not know, so a link cannot put its own text on the page", async () => {
    await visit("INJECTED TEXT");

    await expect.element(page.getByText("The sign-in did not finish.")).toBeInTheDocument();
    await expect.element(page.getByText("INJECTED TEXT")).not.toBeInTheDocument();
    await expect.element(page.getByText("Error code:")).not.toBeInTheDocument();
  });

  it("explains an ended recovery session and points to an administrator when email recovery is not offered", async () => {
    await visit("recovery_session_required");

    await expect.element(page.getByText("Recovery ended")).toBeInTheDocument();
    await expect
      .element(page.getByTestId("recovery-code-next-step"))
      .toMatchTextContent("Ask an administrator for a new code.");
  });

  it("points an ended recovery session to a new link when email recovery is offered", async () => {
    state.emailRecoveryOffered = true;
    await visit("recovery_session_required");

    await expect
      .element(page.getByRole("link", { name: "Request a new link" }))
      .toHaveAttribute("href", "/auth/recovery/email");
  });

  it("says that new relay links wait for the plan to be paid, not to link the relay", async () => {
    await visit("relay_not_linked");

    await expect.element(page.getByText("New sign-ins paused")).toBeVisible();
    await expect.element(page.getByText(/grace period/)).toBeVisible();
    await expect
      .element(page.getByText(/You cannot link it until the plan is paid again/))
      .toBeVisible();
  });
});
