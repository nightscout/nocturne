import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { guide, QuestionScreen } from "@nocturne/web-test-sources/guide-question";
import "@nocturne/web-test-sources/guide-question.css";

/*
 * The checkbox cards of the portal's setup guide, whose tests have no real browser: only one
 * matches :focus-visible, and only for the keyboard.
 */

const box = (name: string) => page.getByRole("checkbox", { name });
const cardOf = (name: string) => box(name).element().closest("label")!;
const FAMILY = "Family or friends";
const SCHOOL = "School or childcare";

/** The width of the ring that shows around an element, in px. */
function ringWidth(element: Element): number {
  const shadows = getComputedStyle(element).boxShadow.match(/0px 0px 0px (\d+)px/g) ?? [];
  return Math.max(0, ...shadows.map((shadow) => Number(shadow.match(/(\d+)px$/)![1])));
}

// A ring grows, and a read before its end finds none.
const still = Object.assign(document.createElement("style"), {
  textContent: "* { transition: none !important }",
});

describe("the focus ring of a checkbox card in the setup guide", () => {
  beforeEach(async () => {
    document.head.append(still);
    guide.clear();
    await render(QuestionScreen, { id: "people" });
    await expect.element(box(SCHOOL)).toBeVisible();
  });
  afterEach(() => {
    still.remove();
    guide.clear();
  });

  it("goes around the card and not around the box, selected or not", async () => {
    box(FAMILY).element().focus();
    await userEvent.keyboard("{Tab}");
    await expect.element(box(SCHOOL)).toHaveFocus();
    await expect.element(box(SCHOOL)).toHaveAttribute("aria-checked", "false");
    expect(ringWidth(cardOf(SCHOOL))).toBe(3);
    expect(ringWidth(box(SCHOOL).element())).toBe(0);
    expect(ringWidth(cardOf(FAMILY))).toBe(0);

    await userEvent.keyboard(" ");
    await expect.element(box(SCHOOL)).toHaveAttribute("aria-checked", "true");
    expect(ringWidth(cardOf(SCHOOL))).toBe(3);
    expect(ringWidth(box(SCHOOL).element())).toBe(0);
    const border = () => getComputedStyle(cardOf(SCHOOL)).borderTopColor;
    const focused = border();
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await expect.element(box(SCHOOL)).not.toHaveFocus();
    expect(border()).toBe(focused);
  });

  it("does not show for a click with the mouse", async () => {
    await userEvent.click(cardOf(SCHOOL));

    await expect.element(box(SCHOOL)).toHaveFocus();
    await expect.element(box(SCHOOL)).toHaveAttribute("aria-checked", "true");
    expect(ringWidth(cardOf(SCHOOL))).toBe(0);
    expect(ringWidth(box(SCHOOL).element())).toBe(0);
  });

  it("is an outline where forced colors remove it, on both kinds of card", async () => {
    const force = (value: "active" | "none") =>
      cdp().send("Emulation.setEmulatedMedia", { features: [{ name: "forced-colors", value }] });
    const outline = (card: Element) => getComputedStyle(card).outlineStyle;
    await force("active");
    try {
      box(FAMILY).element().focus();
      await userEvent.keyboard("{Tab}");
      expect(outline(cardOf(SCHOOL))).toBe("solid");
      expect(outline(cardOf(FAMILY))).toBe("none");

      await render(QuestionScreen, { id: "start" });
      const answer = page.getByRole("radio").first();
      answer.element().focus();
      await userEvent.keyboard("{ArrowDown}");
      expect(outline(document.activeElement!)).toBe("solid");
      expect(outline(answer.element())).toBe("none");
    } finally {
      await force("none");
    }
  });
});
