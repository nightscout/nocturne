import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import type { PendingIdentityLinkDto } from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  add: vi.fn(async (_answer: { offerId: string }) => ({ success: true })),
  decline: vi.fn(async (_answer: { offerId: string }) => ({ success: true })),
  success: vi.fn(),
  error: vi.fn(),
  invalidate: vi.fn(async (_key: string) => {}),
  framed: vi.fn(() => false),
}));

vi.mock("#lib/api/generated/pendingIdentityLinks.generated.remote.js", () => ({
  add: mocks.add,
  decline: mocks.decline,
}));
// The browser runner shows every test page in an iframe.
vi.mock("#lib/framed-document.js", () => ({ isFramedDocument: mocks.framed }));
vi.mock("svelte-sonner", () => ({ toast: { success: mocks.success, error: mocks.error } }));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidate: mocks.invalidate,
}));

import IdentityOfferDialog from "./IdentityOfferDialog.svelte";

function offer(loginName: string | undefined = "octocat"): PendingIdentityLinkDto {
  return {
    providerName: "GitHub",
    question: { offerId: "offer-1", loginName, email: "member@example.com" },
  };
}

const dialog = () => page.getByTestId("identity-offer");

describe("the question about an offered identity", () => {
  beforeEach(() => vi.clearAllMocks());

  it("names the account at the provider and its email, and adds nothing by itself", async () => {
    await render(IdentityOfferDialog, { offer: offer() });

    await expect
      .element(page.getByRole("heading", { name: "Add GitHub account octocat to your account?" }))
      .toBeVisible();
    await expect.element(dialog()).toMatchTextContent("member@example.com");
    expect(mocks.add).not.toHaveBeenCalled();
  });

  it("asks about an account the provider gives no name for", async () => {
    await render(IdentityOfferDialog, {
      offer: { ...offer(), question: { ...offer().question, loginName: undefined } },
    });

    await expect
      .element(page.getByRole("heading", { name: "Add this GitHub account to your account?" }))
      .toBeVisible();
  });

  it("labels a display name as a name, and not as the account's login", async () => {
    const { loginName: _none, ...question } = offer().question!;
    await render(IdentityOfferDialog, {
      offer: { ...offer(), question: { ...question, displayName: "Mona Lisa" } },
    });

    await expect
      .element(page.getByRole("heading", { name: "Add this GitHub account to your account?" }))
      .toBeVisible();
    await expect
      .element(dialog())
      .toMatchTextContent(
        "The name on this GitHub account is Mona Lisa. A person can give their account any name."
      );
  });

  it("shortens a long name on screen and keeps the rest of it reachable", async () => {
    const name = "octocat-".repeat(30);
    await render(IdentityOfferDialog, { offer: offer(name) });

    const shown = page.getByTitle(name);
    await expect.element(shown).toBeVisible();
    expect(shown.element()).toHaveClass("truncate");
  });

  it("asks nothing in a framed document", async () => {
    mocks.framed.mockReturnValueOnce(true);
    await render(IdentityOfferDialog, { offer: offer() });

    await expect.element(dialog()).not.toBeInTheDocument();
  });

  it("asks nothing before the account has signed in", async () => {
    await render(IdentityOfferDialog, { offer: { providerName: "GitHub" } });

    await expect.element(dialog()).not.toBeInTheDocument();
  });

  it("adds the account that was shown, says so and closes", async () => {
    await render(IdentityOfferDialog, { offer: offer() });

    await page.getByRole("button", { name: "Add", exact: true }).click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(mocks.add).toHaveBeenCalledExactlyOnceWith({ offerId: "offer-1" });
    expect(mocks.decline).not.toHaveBeenCalled();
    expect(mocks.success).toHaveBeenCalledExactlyOnceWith("You can now sign in with GitHub.");
    expect(mocks.invalidate).toHaveBeenCalledOnce();
  });

  it("ends the offer when the person does not want it", async () => {
    await render(IdentityOfferDialog, { offer: offer() });

    await page.getByRole("button", { name: "Do not add" }).click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(mocks.decline).toHaveBeenCalledExactlyOnceWith({ offerId: "offer-1" });
    expect(mocks.add).not.toHaveBeenCalled();
    expect(mocks.success).not.toHaveBeenCalled();
  });

  it.each([
    [404, "The time to add this account ended. Sign in with GitHub again."],
    [409, "A different Nocturne account already uses this GitHub account."],
    [500, "Nocturne did not add the GitHub account."],
  ])("says what went wrong on a %i, and closes", async (status, message) => {
    mocks.add.mockRejectedValueOnce(Object.assign(new Error("refused"), { status }));
    await render(IdentityOfferDialog, { offer: offer() });

    await page.getByRole("button", { name: "Add", exact: true }).click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(mocks.error).toHaveBeenCalledOnce();
    expect(mocks.error.mock.calls[0][0]).toContain(message);
    expect(mocks.success).not.toHaveBeenCalled();
  });
});
