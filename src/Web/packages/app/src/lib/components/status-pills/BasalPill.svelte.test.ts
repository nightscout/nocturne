import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import type { BasalPillData } from "#lib/types/status-pills.js";
import BasalPill from "./BasalPill.svelte";

const doseAt = new Date(2026, 0, 15, 14, 30).getTime();

const pump: BasalPillData = { display: "0.850U/h", scheduledBasal: 0.85 };

const injection = (estimatedRate?: number, insulinName?: string): BasalPillData => ({
  injection: { units: 18, mills: doseAt, insulinName, estimatedRate },
  display: "18 U",
});

describe("BasalPill on injections", () => {
  afterEach(() => timeFormat.hydrate("12"));

  it("shows the last dose and how long ago it was given", async () => {
    await render(BasalPill, {
      data: {
        ...injection(0.75, "Tresiba"),
        injection: { units: 18, mills: Date.now() - 9 * 3_600_000 },
      },
    });

    await expect.element(page.getByText("18 U · 9h ago")).toBeVisible();
  });

  it("shows the insulin, the dose time and the estimated rate in the popover", async () => {
    timeFormat.hydrate("24");
    await render(BasalPill, { data: injection(0.75, "Tresiba") });

    await page.getByRole("button", { name: /Basal/ }).click();
    await expect.element(page.getByText("Tresiba")).toBeVisible();
    await expect.element(page.getByText("14:30")).toBeVisible();
    await expect.element(page.getByText("Estimated rate")).toBeVisible();
    await expect.element(page.getByText("0.75 U/h")).toBeVisible();
  });

  it("follows the 12-hour preference for the dose time", async () => {
    timeFormat.hydrate("12");
    await render(BasalPill, { data: injection(0.75, "Tresiba") });

    await page.getByRole("button", { name: /Basal/ }).click();
    await expect.element(page.getByText(/2:30\s?pm/i)).toBeVisible();
  });

  it("omits the estimated rate once no dose covers now", async () => {
    const { container } = await render(BasalPill, { data: injection(undefined, "Tresiba") });

    await page.getByRole("button", { name: /Basal/ }).click();
    await expect.element(page.getByText("Tresiba")).toBeVisible();
    expect(container.textContent).not.toContain("Estimated rate");
  });
});

describe("BasalPill dose time", () => {
  afterEach(() => timeFormat.hydrate("12"));

  it("shows the time alone for a dose given today", async () => {
    timeFormat.hydrate("24");
    const today = new Date();
    today.setHours(0, 5, 0, 0);
    await render(BasalPill, {
      data: { ...injection(0.75), injection: { units: 18, mills: today.getTime() } },
    });

    await page.getByRole("button", { name: /Basal/ }).click();
    await expect.element(page.getByText("00:05", { exact: true })).toBeVisible();
  });

  it("adds the date for a dose given on an earlier day, in the time preference", async () => {
    timeFormat.hydrate("24");
    await render(BasalPill, { data: injection(0.75) });

    await page.getByRole("button", { name: /Basal/ }).click();
    await expect.element(page.getByText(/Jan.*14:30/)).toBeVisible();
  });
});

describe("BasalPill on a pump", () => {
  it("labels the profile rate in the popover per hour", async () => {
    await render(BasalPill, {
      data: {
        ...pump,
        tempBasal: { rate: 1.2, duration: 30, remaining: 20, startTime: doseAt },
      },
    });

    await page.getByRole("button", { name: /Temp basal/ }).click();
    await expect.element(page.getByText("0.850 U/h")).toBeVisible();
  });

  it.each([
    [30, 10, "30 mins", "10 mins"],
    [1, 1, "1 min", "1 min"],
  ])(
    "gives a temp basal of %i minutes and the %i it has left, each as its own",
    async (duration, remaining, whole, left) => {
      await render(BasalPill, {
        data: {
          ...pump,
          tempBasal: { rate: 1.2, duration, remaining, startTime: doseAt },
        },
      });

      await page.getByRole("button", { name: /Temp basal/ }).click();
      const details = page.elementLocator(document.body);
      await expect.element(details).toMatchTextContent(new RegExp(`duration:?\\s*${whole}(?!s)`));
      await expect.element(details).toMatchTextContent(new RegExp(`remaining:?\\s*${left}(?!s)`));
    }
  );

  it("labels a suspended pump as suspended", async () => {
    const { container } = await render(BasalPill, {
      data: { display: "0.000U/h", scheduledBasal: 0.85, suspension: { startTime: doseAt } },
    });

    await page.getByRole("button", { name: /Suspended/ }).click();
    await expect.element(page.getByText("Suspended since")).toBeVisible();
    await expect.element(page.getByText("0.850 U/h")).toBeVisible();
    expect(container.textContent).not.toContain("Temp basal");
  });

  it("leaves out what is not known of a temp basal", async () => {
    await render(BasalPill, {
      data: { display: "0.000U/h", tempBasal: { rate: 0, startTime: doseAt } },
    });

    await page.getByRole("button", { name: /Temp basal/ }).click();
    await expect.element(page.getByText("Active temp basal start")).toBeVisible();
    for (const row of ["duration", "remaining"]) {
      expect(page.getByText(`Active temp basal ${row}`).elements()).toHaveLength(0);
    }
    expect(page.getByText("Basal profile value").elements()).toHaveLength(0);
  });

  it("shows an unknown rate as unknown, not as zero", async () => {
    const { container } = await render(BasalPill, { data: null });

    await expect.element(page.getByText("---U/h")).toBeVisible();
    expect(container.textContent).not.toMatch(/\d/);
  });

  it("shows the rate per hour and no dose rows", async () => {
    const { container } = await render(BasalPill, { data: pump });

    await expect.element(page.getByText("0.850U/h")).toBeVisible();
    expect(container.textContent).not.toContain("·");
  });
});
