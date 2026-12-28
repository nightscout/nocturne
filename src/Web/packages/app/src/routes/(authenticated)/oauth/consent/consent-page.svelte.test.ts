import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";

const { clientInfo, consent, goto } = vi.hoisted(() => ({
  clientInfo: { answer: undefined as unknown, failure: undefined as unknown },
  consent: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("../oauth.remote", async () => {
  const { remoteForm } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getClientInfo: () => remoteQuery(() => clientInfo.answer, { error: () => clientInfo.failure }),
    consentForm: remoteForm((data: unknown) => consent(data)),
  };
});

import ConsentPage from "./+page.svelte";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

const approve = () => browserPage.getByRole("button", { name: "Approve" });

describe("consent approval", () => {
  beforeEach(() => {
    page.data.isHandedOffSession = false;
    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=treatments.readwrite&code_challenge=abc"
    ) as typeof page.url;
    clientInfo.answer = undefined;
    clientInfo.failure = undefined;
  });

  it("keeps Approve disabled until the API says what the app can delete", async () => {
    await render(ConsentPage);

    await expect.element(approve()).toBeVisible();
    await expect.element(approve()).toBeDisabled();
    await expect
      .element(browserPage.getByText("This app cannot delete your data."))
      .not.toBeInTheDocument();
  });

  it("enables Approve beside the deletion disclosure once it is known", async () => {
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    await render(ConsentPage);

    await expect
      .element(
        browserPage.getByText("This app can change and delete the data in the categories above.")
      )
      .toBeVisible();
    await expect.element(approve()).toBeEnabled();
  });

  it.each([
    { app: "a phone app", isKnown: false, isClaimed: true, claimed: true, unknown: false },
    { app: "a web app", isKnown: true, isClaimed: false, claimed: false, unknown: false },
    {
      app: "an app of no directory",
      isKnown: false,
      isClaimed: false,
      claimed: false,
      unknown: true,
    },
  ])("says what is known of $app", async ({ isKnown, isClaimed, claimed, unknown }) => {
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown,
      isClaimed,
      deletionAccess: "ReadWrite",
    };
    await render(ConsentPage);

    await expect.element(approve()).toBeEnabled();
    expect(browserPage.getByText(/Any app can say that it is/).elements()).toHaveLength(
      claimed ? 1 : 0
    );
    expect(
      browserPage.getByText(/not in the Nocturne known app directory/).elements()
    ).toHaveLength(unknown ? 1 : 0);
  });

  it("takes what was approved before from the API, not from the address", async () => {
    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=glucose.read%20treatments.readwrite&code_challenge=abc&existing_scopes=treatments.readwrite"
    ) as typeof page.url;
    clientInfo.answer = { clientId: "trio", isKnown: true, deletionAccess: "ReadWrite" };
    await render(ConsentPage);

    await expect.element(browserPage.getByText("Authorize application")).toBeVisible();
    await expect.element(browserPage.getByText("Previously approved")).not.toBeInTheDocument();
  });

  it("shows apart what the API says was approved before", async () => {
    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=glucose.read%20treatments.readwrite&code_challenge=abc"
    ) as typeof page.url;
    clientInfo.answer = {
      clientId: "trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
      approvedScopes: ["glucose.read"],
    };
    await render(ConsentPage);

    await expect.element(browserPage.getByText("Additional permissions")).toBeVisible();
    await expect.element(browserPage.getByText("Previously approved")).toBeVisible();
  });

  it("shows the error state, with nothing to approve, when the app details do not load", async () => {
    clientInfo.failure = new Error("client-info failed");
    await render(ConsentPage);

    await expect
      .element(browserPage.getByText("Could not load the details of this app."))
      .toBeVisible();
    await expect.element(approve()).not.toBeInTheDocument();
  });

  it("offers a session opened from a sign-in link the sign-in, in place of Approve and Deny", async () => {
    page.data.isHandedOffSession = true;
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
    await render(ConsentPage);

    await expect
      .element(browserPage.getByText("Sign in again to approve or deny this app."))
      .toBeVisible();
    await expect.element(approve()).not.toBeInTheDocument();
    await expect.element(browserPage.getByRole("button", { name: "Deny" })).not.toBeInTheDocument();

    await browserPage.getByRole("button", { name: "Sign in" }).click();
    expect(prompt).toHaveBeenCalledOnce();
    prompt.mockRestore();
  });

  it("shows why the server refused, and keeps Approve usable", async () => {
    consent.mockRejectedValueOnce({
      status: 400,
      body: { message: "The redirect address is not allowed" },
    });
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    await render(ConsentPage);

    await approve().click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("The redirect address is not allowed");
    await expect.element(approve()).toBeEnabled();
  });
});
