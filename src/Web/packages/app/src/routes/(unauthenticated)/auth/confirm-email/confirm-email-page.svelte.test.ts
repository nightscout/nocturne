import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";

const state = vi.hoisted(() => ({
  url: new URL("https://acme.nocturne.example/auth/confirm-email?code=link-code"),
  isAuthenticated: false,
  redeem: vi.fn(),
}));

const navigation = vi.hoisted(() => ({
  replaceState: vi.fn((_url: string, _state: unknown) => {}),
}));

vi.mock("$app/state", () => ({
  page: {
    get url() {
      return state.url;
    },
    state: {},
    get data() {
      return { isAuthenticated: state.isAuthenticated };
    },
  },
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  ...navigation,
}));
vi.mock("#lib/api/generated/emailConfirmations.generated.remote.js", () => ({
  redeem: (request: { code: string }) => state.redeem(request),
}));

import ConfirmEmailPage from "./+page.svelte";

describe("Confirm email page", () => {
  beforeEach(() => {
    state.url = new URL("https://acme.nocturne.example/auth/confirm-email?code=link-code");
    state.isAuthenticated = false;
    state.redeem.mockReset();
    state.redeem.mockResolvedValue(undefined);
    navigation.replaceState.mockClear();
  });

  it("redeems the code, drops it from the address bar and confirms", async () => {
    await render(ConfirmEmailPage);

    await expect.element(page.getByText("Your email address is confirmed")).toBeInTheDocument();
    expect(state.redeem).toHaveBeenCalledWith({ code: "link-code" });
    expect(navigation.replaceState).toHaveBeenCalled();
    expect(navigation.replaceState.mock.calls[0][0]).not.toContain("link-code");
    await expect
      .element(page.getByRole("link", { name: "Sign in" }))
      .toHaveAttribute("href", "/auth/login");
  });

  it("leads a signed-in visitor to the app", async () => {
    state.isAuthenticated = true;
    await render(ConfirmEmailPage);

    await expect
      .element(page.getByRole("link", { name: "Open Nocturne" }))
      .toHaveAttribute("href", "/");
  });

  it("says only that the link expired or was used when it is refused", async () => {
    state.redeem.mockImplementation(async () => error(400, "Bad Request"));
    await render(ConfirmEmailPage);

    await expect
      .element(page.getByText("The link has expired or was already used."))
      .toBeInTheDocument();
    await expect.element(page.getByText("Your email address is confirmed")).not.toBeInTheDocument();
  });

  it.each([
    ["the API is down", () => error(503, "Service Unavailable")],
    [
      "the network drops",
      () => {
        throw new TypeError("Failed to fetch");
      },
    ],
    ["the rate limiter turns it away", () => error(429, "Too many requests")],
  ])("offers the same link again when %s", async (_name, fail) => {
    state.redeem.mockImplementation(async () => fail());
    await render(ConfirmEmailPage);

    await expect.element(page.getByRole("alert")).toMatchTextContent(/try again/);
    expect(page.getByText("The link has expired or was already used.").elements()).toHaveLength(0);

    state.redeem.mockResolvedValue(undefined);
    await page.getByRole("button", { name: "Try again" }).click();

    await expect.element(page.getByText("Your email address is confirmed")).toBeInTheDocument();
    expect(state.redeem.mock.calls).toEqual([[{ code: "link-code" }], [{ code: "link-code" }]]);
  });

  it("refuses a visit with no code without calling the API", async () => {
    state.url = new URL("https://acme.nocturne.example/auth/confirm-email");
    await render(ConfirmEmailPage);

    await expect
      .element(page.getByText("The link has expired or was already used."))
      .toBeInTheDocument();
    expect(state.redeem).not.toHaveBeenCalled();
  });
});
