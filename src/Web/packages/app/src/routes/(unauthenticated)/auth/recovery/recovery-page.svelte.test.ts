import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  url: new URL("https://acme.nocturne.example/auth/recovery"),
  shallow: null as { url: URL } | null,
  redeem: vi.fn(),
  emailRecoveryOffered: false,
  pageData: {} as Record<string, unknown>,
}));

const navigation = vi.hoisted(() => ({
  goto: vi.fn(async (_url: string, _options?: unknown) => {}),
  replaceState: vi.fn((_url: string, _state: unknown) => {}),
}));

vi.mock("$app/state", () => ({
  page: {
    get url() {
      return state.url;
    },
    get shallow() {
      return state.shallow;
    },
    state: {},
    get data() {
      return state.pageData;
    },
  },
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  ...navigation,
}));

vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  recoveryModeRedeem: (request: { code: string }) => state.redeem(request),
  getAuthStatus: () => remoteQuery(() => ({ emailRecoveryOffered: state.emailRecoveryOffered })),
}));

vi.mock("#lib/api/generated/memberRecoveries.generated.remote.js", () => ({
  getLockedOutMembers: () =>
    remoteQuery(() => [
      {
        subjectId: "11111111-1111-1111-1111-111111111111",
        name: "Alex",
        username: "alex",
        hasRecoveryCodes: false,
      },
    ]),
  issueRecoveryCode: vi.fn(),
}));

import RecoveryPage from "./+page.svelte";

describe("Recovery mode page", () => {
  beforeEach(() => {
    state.url = new URL("https://acme.nocturne.example/auth/recovery");
    state.emailRecoveryOffered = false;
    state.shallow = null;
    state.pageData = { isAuthenticated: false };
    state.redeem.mockReset();
    state.redeem.mockResolvedValue({ username: "alex" });
    navigation.goto.mockClear();
    navigation.replaceState.mockClear();
  });

  it("spends a typed code and moves on to registering a passkey for its account", async () => {
    await render(RecoveryPage);

    await page.getByLabelText("Recovery code from your administrator").fill("  typed-code  ");
    await page.getByRole("button", { name: "Continue" }).click();

    await vi.waitFor(() => expect(navigation.goto).toHaveBeenCalled());
    expect(state.redeem).toHaveBeenCalledWith({ code: "typed-code" });
    expect(navigation.goto.mock.calls[0][0]).toContain("/auth/recovery/passkey?username=alex");
  });

  it("redeems the code a link carries straight away and drops it from the address bar", async () => {
    state.url = new URL("https://acme.nocturne.example/auth/recovery?code=linked-code");

    await render(RecoveryPage);

    await vi.waitFor(() => expect(navigation.goto).toHaveBeenCalled());
    expect(state.redeem).toHaveBeenCalledWith({ code: "linked-code" });
    expect(navigation.replaceState).toHaveBeenCalled();
  });

  it("does not send the linked code again on Back, when the address no longer shows it", async () => {
    state.url = new URL("https://acme.nocturne.example/auth/recovery?code=linked-code");
    state.shallow = { url: new URL("https://acme.nocturne.example/auth/recovery") };
    await render(RecoveryPage);

    await expect
      .element(page.getByLabelText("Recovery code from your administrator"))
      .toHaveValue("");
    expect(state.redeem).not.toHaveBeenCalled();
  });

  it("explains a code that no longer works", async () => {
    state.redeem.mockImplementation(async () => error(400, "Bad Request"));
    await render(RecoveryPage);

    await page.getByLabelText("Recovery code from your administrator").fill("spent-code");
    await page.getByRole("button", { name: "Continue" }).click();

    await expect
      .element(
        page.getByText("That recovery code or link has expired or was already used.", {
          exact: false,
        })
      )
      .toBeInTheDocument();
    expect(navigation.goto).not.toHaveBeenCalled();
  });

  it("sends a refused code or link to the request page when email recovery is offered", async () => {
    state.emailRecoveryOffered = true;
    state.redeem.mockImplementation(async () => error(400, "Bad Request"));
    await render(RecoveryPage);

    await page.getByLabelText("Recovery code from your administrator").fill("spent-code");
    await page.getByRole("button", { name: "Continue" }).click();

    await expect
      .element(page.getByRole("link", { name: "Request a new link" }))
      .toHaveAttribute("href", "/auth/recovery/email");
  });

  it("points a refused code to an administrator, with no request page, when email recovery is not offered", async () => {
    state.redeem.mockImplementation(async () => error(400, "Bad Request"));
    await render(RecoveryPage);

    await page.getByLabelText("Recovery code from your administrator").fill("spent-code");
    await page.getByRole("button", { name: "Continue" }).click();

    await expect
      .element(page.getByTestId("recovery-code-next-step"))
      .toMatchTextContent("Ask an administrator for a new code.");
    await expect
      .element(page.getByRole("link", { name: "Request a new link" }))
      .not.toBeInTheDocument();
  });

  it("reports a throttled attempt as throttled", async () => {
    state.redeem.mockImplementation(async () => error(429, "Too many requests"));
    await render(RecoveryPage);

    await page.getByLabelText("Recovery code from your administrator").fill("any-code");
    await page.getByRole("button", { name: "Continue" }).click();

    await expect
      .element(page.getByText("Too many attempts.", { exact: false }))
      .toBeInTheDocument();
  });

  it.each([
    ["the API is down", () => error(503, "Service Unavailable")],
    [
      "the network drops",
      () => {
        throw new TypeError("Failed to fetch");
      },
    ],
  ])("keeps the code and does not call it spent when %s", async (_name, fail) => {
    state.url = new URL("https://acme.nocturne.example/auth/recovery?code=good-code");
    state.redeem.mockImplementation(async () => fail());
    await render(RecoveryPage);

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent(
        "Nocturne could not check the recovery code or link. Wait a minute and try again."
      );
    expect(page.getByTestId("recovery-code-next-step").elements()).toHaveLength(0);
    await expect
      .element(page.getByLabelText("Recovery code from your administrator"))
      .toHaveValue("good-code");
    await expect.element(page.getByRole("button", { name: "Continue" })).toBeEnabled();
  });

  it("offers a signed-in member the recovery link of a locked-out member", async () => {
    state.pageData = { isAuthenticated: true };
    await render(RecoveryPage);

    await expect.element(page.getByRole("button", { name: "Create link" })).toBeInTheDocument();
    expect(page.getByText("Sign in again to make a recovery link.").elements()).toHaveLength(0);
  });

  it("gives a handed-off session a sign-in in place of the recovery link", async () => {
    state.pageData = { isAuthenticated: true, isHandedOffSession: true };
    await render(RecoveryPage);

    await expect.element(page.getByText("Alex", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Sign in again to make a recovery link.")).toBeVisible();
    expect(page.getByRole("button", { name: "Create link" }).elements()).toHaveLength(0);
  });
});
