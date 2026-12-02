import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import HoldButton from "./HoldButton.svelte";

const HOLD_MS = 200;

function press(button: Element, type: "pointerdown" | "pointerup" | "pointerleave") {
  button.dispatchEvent(new PointerEvent(type, { bubbles: true, button: 0, isPrimary: true }));
}

function touch(button: Element, type: "pointerdown" | "pointermove", at: { x: number; y: number }) {
  button.dispatchEvent(
    new PointerEvent(type, {
      bubbles: true,
      button: type === "pointerdown" ? 0 : -1,
      isPrimary: true,
      pointerId: 7,
      pointerType: "touch",
      clientX: at.x,
      clientY: at.y,
    })
  );
}

function middleOf(button: Element) {
  const box = button.getBoundingClientRect();
  return { x: box.left + box.width / 2, y: box.top + box.height / 2 };
}

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

describe("HoldButton", () => {
  it("does nothing on a single tap", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });

    await page.getByRole("button", { name: "Hold to acknowledge" }).click();
    await wait(HOLD_MS * 2);

    expect(onHeld).not.toHaveBeenCalled();
  });

  it("runs only once the press has lasted the hold, and shows its progress", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();

    press(button, "pointerdown");
    await wait(HOLD_MS / 2);
    expect(onHeld).not.toHaveBeenCalled();
    expect(button.hasAttribute("data-holding")).toBe(true);

    await vi.waitFor(() => expect(onHeld).toHaveBeenCalledOnce());
    press(button, "pointerup");
  });

  it("cancels when the press ends early", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();

    press(button, "pointerdown");
    await wait(HOLD_MS / 2);
    press(button, "pointerup");
    await wait(HOLD_MS);

    expect(onHeld).not.toHaveBeenCalled();
    expect(button.hasAttribute("data-holding")).toBe(false);
  });

  it("cancels when the finger slides off", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();

    press(button, "pointerdown");
    await wait(HOLD_MS / 2);
    press(button, "pointerleave");
    await wait(HOLD_MS);

    expect(onHeld).not.toHaveBeenCalled();
  });

  it("cancels when a finger slides off, though a touch sends no pointerleave", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();
    const middle = middleOf(button);

    touch(button, "pointerdown", middle);
    await wait(HOLD_MS / 2);
    touch(button, "pointermove", { x: middle.x, y: button.getBoundingClientRect().bottom + 40 });
    await wait(HOLD_MS);

    expect(onHeld).not.toHaveBeenCalled();
    expect(button.hasAttribute("data-holding")).toBe(false);
  });

  it("keeps a touch that moves on the button", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();
    const middle = middleOf(button);

    touch(button, "pointerdown", middle);
    touch(button, "pointermove", { x: middle.x + 2, y: middle.y + 1 });

    await vi.waitFor(() => expect(onHeld).toHaveBeenCalledOnce());
  });

  it("works from the keyboard: holding Enter runs it, letting go early does not", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to snooze for 15 minutes", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to snooze for 15 minutes" });
    (button.element() as HTMLElement).focus();

    await userEvent.keyboard("{Enter>}");
    await wait(HOLD_MS / 2);
    await userEvent.keyboard("{/Enter}");
    await wait(HOLD_MS);
    expect(onHeld).not.toHaveBeenCalled();

    await userEvent.keyboard("{Enter>}");
    await vi.waitFor(() => expect(onHeld).toHaveBeenCalledOnce());
    await userEvent.keyboard("{/Enter}");
  });

  it("does nothing while disabled", async () => {
    const onHeld = vi.fn();
    render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld, disabled: true });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();

    press(button, "pointerdown");
    await wait(HOLD_MS * 2);

    expect(onHeld).not.toHaveBeenCalled();
  });
});
