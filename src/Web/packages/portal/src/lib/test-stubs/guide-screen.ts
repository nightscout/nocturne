import { flushSync, mount, tick, unmount, type Component } from "svelte";
import { vi } from "vitest";
import { goto } from "$app/navigation";

// happy-dom has no animations, and no test waits for one.
Element.prototype.animate = () => ({ cancel() {}, currentTime: 0 }) as unknown as Animation;

let screen: ReturnType<typeof mount> | undefined;

export function close(): void {
  if (screen) void unmount(screen);
  screen = undefined;
  document.body.innerHTML = "";
}

/** Shows one screen of the setup guide, in place of the one before it. */
export function show<Props extends Record<string, unknown>>(
  screenOf: Component<Props>,
  props: Props
): void {
  close();
  screen = mount(screenOf, { target: document.body, props });
  flushSync();
}

export const control = (name: string) =>
  [...document.querySelectorAll<HTMLElement>("button, a, label, summary, [role=radio]")].find(
    (el) => el.textContent?.replace(/\s+/g, " ").trim().startsWith(name)
  );

export async function press(name: string): Promise<void> {
  const found = control(name);
  if (!found) throw new Error(`There is no ${name}`);
  found.click();
  flushSync();
  await tick();
}

export async function type(selector: string, value: string): Promise<void> {
  const field = document.querySelector<HTMLInputElement>(selector)!;
  field.value = value;
  field.dispatchEvent(new Event("input", { bubbles: true }));
  flushSync();
  await tick();
}

export const isOff = (name: string) => control(name)?.hasAttribute("disabled");

/** The hashes that the guide opened. */
export const opened = () =>
  vi.mocked(goto).mock.calls.map(([url]) => String(url).split("#")[1] ?? "");

export const text = () => document.body.textContent!.replace(/\s+/g, " ");
