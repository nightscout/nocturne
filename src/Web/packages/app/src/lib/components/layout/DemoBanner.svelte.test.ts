import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import DemoBanner from "./DemoBanner.svelte";

const IN_TWENTY_MINUTES = new Date(Date.now() + 20 * 60_000 + 30_000).toISOString();
const IN_TWO_HOURS = new Date(Date.now() + 2 * 60 * 60_000 + 30_000).toISOString();

describe("DemoBanner", () => {
  it("names the personal persona and links to the clinic view through the session endpoint", async () => {
    await render(DemoBanner, {
      props: {
        persona: "personal",
        nextResetAt: IN_TWO_HOURS,
        nextVisitorResetAt: null,
      },
    });

    await expect.element(page.getByText("Demo, synthetic data", { exact: true })).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "See it as a clinic" }))
      .toHaveAttribute("href", "/api/v4/demo/session?as=clinic&redirect=/people");
    await expect.element(page.getByText("Resets in 2h", { exact: true })).toBeVisible();
  });

  it("names the clinic persona and links to the personal view through the session endpoint", async () => {
    await render(DemoBanner, {
      props: {
        persona: "clinic",
        nextResetAt: IN_TWO_HOURS,
        nextVisitorResetAt: IN_TWENTY_MINUTES,
      },
    });

    await expect
      .element(
        page.getByText("Demo, Demotown Diabetes Clinic, synthetic data", {
          exact: true,
        })
      )
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "See it as a person" }))
      .toHaveAttribute("href", "/api/v4/demo/session?redirect=/");
    await expect.element(page.getByText("Resets in 20m")).toBeVisible();
  });

  it("hides the clinic countdown when the visitor reset is not scheduled", async () => {
    await render(DemoBanner, {
      props: {
        persona: "clinic",
        nextResetAt: IN_TWO_HOURS,
        nextVisitorResetAt: null,
      },
    });

    await expect
      .element(page.getByText("Demo, Demotown Diabetes Clinic, synthetic data"))
      .toBeVisible();
    expect(page.getByText(/Resets in/).elements()).toHaveLength(0);
  });

  it("offers no other persona on a site that cannot sign one in", async () => {
    await render(DemoBanner, {
      props: {
        persona: "clinic",
        nextResetAt: null,
        nextVisitorResetAt: null,
        canSwitch: false,
      },
    });

    await expect
      .element(page.getByText("Demo, Demotown Diabetes Clinic, synthetic data"))
      .toBeVisible();
    expect(page.getByRole("link").elements()).toHaveLength(0);
  });
});

describe("DemoBanner countdown", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  const props = (resetAt: string) => ({
    persona: "personal" as const,
    nextResetAt: resetAt,
    nextVisitorResetAt: null,
  });

  it("counts down as the minutes pass, and not before a minute has passed", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const start = Date.now();
    await render(DemoBanner, {
      props: props(new Date(start + 20 * 60_000 + 15_000).toISOString()),
    });
    await expect.element(page.getByText("Resets in 20m")).toBeVisible();

    await vi.advanceTimersByTimeAsync(59_000);
    await expect.element(page.getByText("Resets in 20m")).toBeVisible();

    await vi.advanceTimersByTimeAsync(1_000);
    await expect.element(page.getByText("Resets in 19m")).toBeVisible();
  });

  it("says it is resetting once the reset time has passed", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    await render(DemoBanner, { props: props(new Date(Date.now() + 30_000).toISOString()) });
    await expect.element(page.getByText("Resets in 0m")).toBeVisible();

    await vi.advanceTimersByTimeAsync(60_000);

    await expect.element(page.getByText("Resetting soon")).toBeVisible();
  });

  it("holds no timer once it is gone", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const screen = await render(DemoBanner, {
      props: props(new Date(Date.now() + 3_600_000).toISOString()),
    });
    await expect.element(page.getByText("Resets in 1h", { exact: true })).toBeVisible();
    expect(vi.getTimerCount()).toBe(1);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});
