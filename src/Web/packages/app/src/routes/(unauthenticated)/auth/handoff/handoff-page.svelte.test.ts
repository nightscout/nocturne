import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { error } from "@sveltejs/kit";

const state = vi.hoisted(() => ({
  url: new URL("https://acme.nocturne.example/auth/handoff"),
  shallow: null as { url: URL } | null,
  exchange: vi.fn(),
  replaceState: vi.fn(),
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
  },
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  replaceState: state.replaceState,
}));
vi.mock("#lib/api/generated/index.js", () => ({ exchangeLoginCode: state.exchange }));

import HandoffPage from "./+page.svelte";

const SPENT = "This sign-in link has expired or was already used.";
const OUTAGE = "Nocturne could not complete the sign-in. Wait a minute and try again.";
const retry = () => page.getByRole("button", { name: "Try again" });
const signInNormally = () => page.getByRole("link", { name: "Sign in normally" });

describe("login handoff page", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    state.shallow = null;
    state.url = new URL("https://acme.nocturne.example/auth/handoff?code=abc&returnUrl=/reports");
  });

  it.each([400, 404])(
    "says the link is spent when the API refuses the code with a %i",
    async (status) => {
      state.exchange.mockImplementation(async () => error(status, "Refused."));
      await render(HandoffPage);

      await expect.element(page.getByText(SPENT)).toBeVisible();
      await expect.element(signInNormally()).toHaveAttribute("href", "/auth/login");
      expect(retry().elements()).toHaveLength(0);
    }
  );

  it("asks for the link again, and does not call it spent, when the page has no code", async () => {
    state.url = new URL("https://acme.nocturne.example/auth/handoff");
    await render(HandoffPage);

    await expect.element(page.getByText("This page has no sign-in code")).toBeVisible();
    expect(page.getByText(SPENT).elements()).toHaveLength(0);
    expect(state.exchange).not.toHaveBeenCalled();
  });

  it.each([
    ["the API is down", () => error(503, "Service Unavailable"), OUTAGE],
    ["the API fails", () => error(500, "Internal detail"), OUTAGE],
    [
      "the network drops",
      () => {
        throw new TypeError("Failed to fetch");
      },
      OUTAGE,
    ],
    [
      "the rate limiter turns it away",
      () => error(429, "Too many requests"),
      "Too many attempts. Wait a minute and try again.",
    ],
  ])("offers the same link again when %s", async (_name, fail, copy) => {
    state.exchange.mockImplementation(async () => fail());
    await render(HandoffPage);

    await expect.element(page.getByText(copy)).toBeVisible();
    await expect.element(signInNormally()).toHaveAttribute("href", "/auth/login");
    expect(page.getByText(SPENT).elements()).toHaveLength(0);

    state.exchange.mockImplementation(async () => error(400, "Refused."));
    await retry().click();

    await expect.element(page.getByText(SPENT)).toBeVisible();
    expect(retry().elements()).toHaveLength(0);
    expect(state.exchange.mock.calls).toEqual([
      [{ code: "abc", returnUrl: "/reports" }],
      [{ code: "abc", returnUrl: "/reports" }],
    ]);
  });

  it("does not send the code again on Back, when the address no longer shows it", async () => {
    state.shallow = { url: new URL("https://acme.nocturne.example/auth/handoff") };
    await render(HandoffPage);

    await expect.element(page.getByText("This page has no sign-in code")).toBeVisible();
    expect(state.exchange).not.toHaveBeenCalled();
  });

  it("goes where the API says when a second try succeeds", async () => {
    state.exchange.mockImplementation(async () => error(503, "Service Unavailable"));
    await render(HandoffPage);
    await expect.element(retry()).toBeVisible();

    state.exchange.mockResolvedValue({ returnUrl: "#signed-in" });
    await retry().click();

    await vi.waitFor(() => expect(window.location.hash).toBe("#signed-in"));
    window.location.hash = "";
  });

  it("offers no second try while one is under way", async () => {
    state.exchange.mockImplementation(async () => error(503, "Service Unavailable"));
    await render(HandoffPage);
    await expect.element(retry()).toBeVisible();

    state.exchange.mockImplementation(() => new Promise(() => {}));
    await retry().click();

    await expect.element(page.getByText("Signing you in", { exact: true })).toBeVisible();
    expect(retry().elements()).toHaveLength(0);
  });

  it("takes the code out of the address bar", async () => {
    state.exchange.mockImplementation(() => new Promise(() => {}));
    await render(HandoffPage);

    await vi.waitFor(() => expect(state.replaceState).toHaveBeenCalledWith("/auth/handoff", {}));
  });
});
