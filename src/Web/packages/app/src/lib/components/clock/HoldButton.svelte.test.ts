import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import HoldButton from "./HoldButton.svelte";

const HOLD_MS = 200;

function press(button: Element, type: "pointerdown" | "pointerup" | "pointerleave") {
  button.dispatchEvent(new PointerEvent(type, { bubbles: true, button: 0, isPrimary: true }));
}

function key(button: Element, type: "keydown" | "keyup") {
  button.dispatchEvent(new KeyboardEvent(type, { bubbles: true, cancelable: true, key: "Enter" }));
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
  describe("with the clock held by the test", () => {
    beforeEach(() => {
      vi.useFakeTimers();
    });

    afterEach(() => {
      vi.useRealTimers();
    });

    async function mount() {
      const onHeld = vi.fn();
      await render(HoldButton, {
        label: "Hold to acknowledge",
        holdMs: HOLD_MS,
        onHeld,
      });
      const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();
      return { onHeld, button };
    }

    it("does nothing on a single tap", async () => {
      const { onHeld, button } = await mount();

      press(button, "pointerdown");
      press(button, "pointerup");
      await vi.advanceTimersByTimeAsync(HOLD_MS * 2);

      expect(onHeld).not.toHaveBeenCalled();
    });

    it("runs only once the press has lasted the hold, and shows its progress", async () => {
      const { onHeld, button } = await mount();

      press(button, "pointerdown");
      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      expect(onHeld).not.toHaveBeenCalled();
      expect(button.hasAttribute("data-holding")).toBe(true);

      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      expect(onHeld).toHaveBeenCalledOnce();
      expect(button.hasAttribute("data-holding")).toBe(false);
    });

    it("cancels when the press ends early", async () => {
      const { onHeld, button } = await mount();

      press(button, "pointerdown");
      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      press(button, "pointerup");
      await vi.advanceTimersByTimeAsync(HOLD_MS);

      expect(onHeld).not.toHaveBeenCalled();
      expect(button.hasAttribute("data-holding")).toBe(false);
    });

    it("cancels when the finger slides off", async () => {
      const { onHeld, button } = await mount();

      press(button, "pointerdown");
      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      press(button, "pointerleave");
      await vi.advanceTimersByTimeAsync(HOLD_MS);

      expect(onHeld).not.toHaveBeenCalled();
    });

    it("cancels when a finger slides off, though a touch sends no pointerleave", async () => {
      const { onHeld, button } = await mount();
      const middle = middleOf(button);

      touch(button, "pointerdown", middle);
      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      touch(button, "pointermove", {
        x: middle.x,
        y: button.getBoundingClientRect().bottom + 40,
      });
      await vi.advanceTimersByTimeAsync(HOLD_MS);

      expect(onHeld).not.toHaveBeenCalled();
      expect(button.hasAttribute("data-holding")).toBe(false);
    });

    it("lets go of a held Enter early without running", async () => {
      const { onHeld, button } = await mount();

      key(button, "keydown");
      await vi.advanceTimersByTimeAsync(HOLD_MS / 2);
      key(button, "keyup");
      await vi.advanceTimersByTimeAsync(HOLD_MS);

      expect(onHeld).not.toHaveBeenCalled();
    });
  });

  it("keeps a touch that moves on the button", async () => {
    const onHeld = vi.fn();
    await render(HoldButton, { label: "Hold to acknowledge", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();
    const middle = middleOf(button);

    touch(button, "pointerdown", middle);
    touch(button, "pointermove", { x: middle.x + 2, y: middle.y + 1 });

    await vi.waitFor(() => expect(onHeld).toHaveBeenCalledOnce());
  });

  it("runs when Enter is held from the keyboard", async () => {
    const onHeld = vi.fn();
    await render(HoldButton, { label: "Hold to snooze for 15 minutes", holdMs: HOLD_MS, onHeld });
    const button = page.getByRole("button", { name: "Hold to snooze for 15 minutes" });
    (button.element() as HTMLElement).focus();

    await userEvent.keyboard("{Enter>}");
    await vi.waitFor(() => expect(onHeld).toHaveBeenCalledOnce());
    await userEvent.keyboard("{/Enter}");
  });

  it("does nothing while disabled", async () => {
    const onHeld = vi.fn();
    await render(HoldButton, {
      label: "Hold to acknowledge",
      holdMs: HOLD_MS,
      onHeld,
      disabled: true,
    });
    const button = page.getByRole("button", { name: "Hold to acknowledge" }).element();

    press(button, "pointerdown");
    await wait(HOLD_MS * 2);

    expect(onHeld).not.toHaveBeenCalled();
  });
});
