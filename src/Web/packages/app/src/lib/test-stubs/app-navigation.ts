/** Stub for $app/navigation in browser test environment. */
import type { BeforeNavigate } from "$app/navigation";
import { onDestroy } from "svelte";
import { page } from "./app-state";

export function goto(_url: string, _opts?: unknown) {
  return Promise.resolve();
}

export function invalidate(_url: string) {
  return Promise.resolve();
}

export function invalidateAll() {
  return Promise.resolve();
}

export function refreshAll() {
  return Promise.resolve();
}

const guards = new Set<(navigation: BeforeNavigate) => void>();

/** Holds the callback while its component is mounted; {@link tryToLeave} calls it. */
export function beforeNavigate(callback: (navigation: BeforeNavigate) => void) {
  guards.add(callback);
  onDestroy(() => guards.delete(callback));
}

/**
 * Navigates as far as the page's guards let it, and returns whether one of them cancelled. `to` is
 * null for a reload or a closed tab, which SvelteKit reports as `leave`.
 */
export function tryToLeave(
  to: string | null,
  {
    type = to === null ? "leave" : "link",
    shallow = false,
    willUnload = to === null,
    delta = undefined as number | undefined,
    complete = Promise.resolve(),
  } = {}
): boolean {
  let cancelled = false;
  const navigation = {
    type,
    from: null,
    to: to === null ? null : { url: new URL(to, window.location.href) },
    shallow,
    willUnload,
    delta,
    complete,
    cancel: () => (cancelled = true),
  } as unknown as BeforeNavigate;
  for (const guard of guards) guard(navigation);
  return cancelled;
}

export function afterNavigate(_callback: unknown) {}

export function onNavigate(_callback: unknown) {}

/**
 * Shallow routing: `page.shallow` and `page.state` change, nothing navigates. As in SvelteKit, they
 * change after an `await`, so a caller still reads the old address on its next line.
 */
async function setShallowState(url: string | URL, state: App.PageState) {
  await Promise.resolve();
  const shown = page.shallow?.url ?? page.url;
  page.shallow = { params: null, route: null, url: new URL(url, shown) };
  page.state = state;
}

export function replaceState(url: string | URL, state: App.PageState): Promise<void> {
  return setShallowState(url, state);
}

export function pushState(url: string | URL, state: App.PageState): Promise<void> {
  return setShallowState(url, state);
}

export function preloadData(_url: string) {
  return Promise.resolve();
}

export function preloadCode(..._urls: string[]) {
  return Promise.resolve();
}
