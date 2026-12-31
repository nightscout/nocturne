import { expect, vi } from "vitest";
import { cdp } from "vitest/browser";

/** The parts of the glucose field that the bar keeps. */
export type KeptPart = "leading" | "value" | "unit" | "arrow" | "word" | "age";

const glucoseField = () => document.querySelector<HTMLElement>('[data-slot="glucose-field"]')!;
export const glucoseFieldParts = (name: string) => [
  ...glucoseField().querySelectorAll<HTMLElement>(`[data-part=${name}]`),
];

export const painted = () =>
  new Promise<void>((resolve) =>
    requestAnimationFrame(() => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = () => resolve();
      port2.postMessage(null);
    })
  );

export async function scrollPageTo(y: number) {
  window.scrollTo(0, y);
  await painted();
  await painted();
}

/** Scrolls and has the field follow, without the wait for a frame that a real scroll has. */
export async function stepTo(y: number) {
  window.scrollTo(0, y);
  vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
    queueMicrotask(() => callback(0));
    return 1;
  });
  window.dispatchEvent(new Event("scroll"));
  vi.unstubAllGlobals();
  await Promise.resolve();
}

/** 0 to `end` in steps of 8px, and back. */
export function downAndUp(end: number): number[] {
  const down = Array.from({ length: Math.ceil(end / 8) + 1 }, (_, i) => i * 8);
  return [...down, ...down.toReversed()];
}

/** Undo it with {@link anyMotion}. */
export async function motion(value: "reduce" | "no-preference") {
  await cdp().send("Emulation.setEmulatedMedia", {
    features: [{ name: "prefers-reduced-motion", value }],
  });
}
export const anyMotion = () => cdp().send("Emulation.setEmulatedMedia", { features: [] });

/** Each of these parts is on the screen one time, can be read, and touches no other. */
export function expectReadable(there: readonly KeptPart[], chrome = 0) {
  const box = glucoseField().getBoundingClientRect();
  const colored = document.querySelector<HTMLElement>('[data-slot="glucose-bar"]')!;
  const grown = parseFloat(getComputedStyle(glucoseField()).getPropertyValue("--grow")) || 0;
  const lower = colored.getBoundingClientRect().bottom;
  const seen = there.map((name) => {
    const found = glucoseFieldParts(name).filter((part) => part.getBoundingClientRect().width > 0);
    expect(found, name).toHaveLength(1);
    const rect = found[0]!.getBoundingClientRect();
    expect(Number(getComputedStyle(found[0]!).opacity), `${name} shows`).toBeGreaterThanOrEqual(
      0.4
    );
    expect(rect.top, `${name} is below the top`).toBeGreaterThanOrEqual(chrome - 0.5);
    expect(rect.bottom, `${name} is above the lower edge`).toBeLessThanOrEqual(lower + 0.5);
    expect(rect.right, `${name} is in the field`).toBeLessThanOrEqual(box.right + 0.5);
    expect(rect.left, `${name} is on the color`).toBeGreaterThanOrEqual(box.left - grown);
    return { name, rect };
  });
  for (const [i, a] of seen.entries())
    for (const b of seen.slice(i + 1)) {
      const wide = Math.min(a.rect.right, b.rect.right) - Math.max(a.rect.left, b.rect.left);
      const high = Math.min(a.rect.bottom, b.rect.bottom) - Math.max(a.rect.top, b.rect.top);
      expect(Math.min(wide, high), `${a.name} touches ${b.name}`).toBeLessThanOrEqual(0.5);
    }
}
