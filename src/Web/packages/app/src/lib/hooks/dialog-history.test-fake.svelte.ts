/**
 * A reactive stand-in for `$app/state` and the shallow-routing half of `$app/navigation`. Like
 * SvelteKit, `pushState` and `replaceState` apply their URL and state a task after the call, so a
 * hook can run between the call and the state it set; `back` pops the stack the same way.
 * `page.url` stays the address of the last navigation.
 */

interface Entry {
  shallow: { url: URL } | null;
  state: Record<string, unknown>;
}

export const page = $state<Entry & { url: URL }>({
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- replaced whole, never mutated, as SvelteKit replaces page.url
  url: new URL("http://localhost/"),
  shallow: null,
  state: {},
});

const stack: Entry[] = [];

function resolve(url: string | URL): URL {
  return new URL(url, page.shallow?.url ?? page.url);
}

export function reset(url = "http://localhost/"): void {
  stack.length = 0;
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- replaced whole, never mutated, as SvelteKit replaces page.url
  page.url = new URL(url);
  page.shallow = null;
  page.state = {};
}

/** What a reload of the page data does: a new `page.url`, from the address of the last navigation. */
export function reloadData(): void {
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- replaced whole, never mutated, as SvelteKit replaces page.url
  page.url = new URL(page.url.href);
}

export function pushState(url: string | URL, state: Record<string, unknown>): void {
  stack.push({ shallow: page.shallow, state: page.state });
  const next = resolve(url);
  setTimeout(() => {
    page.shallow = { url: next };
    page.state = state;
  });
}

export function replaceState(url: string | URL, state: Record<string, unknown>): void {
  const next = resolve(url);
  setTimeout(() => {
    page.shallow = { url: next };
    page.state = state;
  });
}

/** What `history.back()` does to SvelteKit's page: the previous entry, a task later. */
export function back(): void {
  setTimeout(() => {
    const previous = stack.pop();
    if (!previous) return;
    page.shallow = previous.shallow;
    page.state = previous.state;
  });
}
