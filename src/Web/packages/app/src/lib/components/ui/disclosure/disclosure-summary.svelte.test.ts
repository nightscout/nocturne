import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import Harness from "./Harness.test.svelte";

const summary = (text: string) => page.getByText(text, { exact: true });
const chevron = (text: string) => summary(text).element().querySelector("svg")!;
const turn = (text: string) => getComputedStyle(chevron(text)).rotate;

afterEach(async () => {
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen", features: [] });
});

describe("DisclosureSummary", () => {
  it("shows a chevron in place of the browser's triangle, and turns it while open", async () => {
    await render(Harness);

    expect(getComputedStyle(summary("Outer").element()).display).toBe("flex");
    expect(chevron("Outer").getBoundingClientRect().width).toBeGreaterThan(0);
    expect(turn("Outer")).toBe("none");

    await summary("Outer").click();
    await expect.poll(() => turn("Outer")).toBe("90deg");

    await summary("Outer").click();
    await expect.poll(() => turn("Outer")).toBe("none");
  });

  it("turns only the chevron of the part that is open", async () => {
    await render(Harness);

    await summary("Outer").click();
    await expect.poll(() => turn("Outer")).toBe("90deg");

    expect(turn("Inner")).toBe("none");
  });

  it("opens from the keyboard, with a focus ring", async () => {
    await render(Harness);

    await userEvent.keyboard("{Tab}");
    await expect.element(summary("Outer")).toHaveFocus();
    expect(getComputedStyle(summary("Outer").element()).boxShadow).toContain("3px");

    await userEvent.keyboard("{Enter}");
    await expect.element(summary("Inner")).toBeVisible();
  });

  it("shows no chevron on paper, where every part prints open", async () => {
    await render(Harness);

    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

    expect(getComputedStyle(chevron("Outer")).display).toBe("none");
  });

  it("turns at once for a person who asks for less motion", async () => {
    await cdp().send("Emulation.setEmulatedMedia", {
      features: [{ name: "prefers-reduced-motion", value: "reduce" }],
    });
    await render(Harness);

    expect(getComputedStyle(chevron("Outer")).transitionProperty).toBe("none");
  });
});
