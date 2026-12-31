/** Stub for $app/state in browser test environment. */
/** Route data. Declared wide so a test can stand in whatever its component reads. */
const data: Record<string, unknown> = {};

export const page = {
  url: new URL("http://localhost"),
  params: {},
  route: { id: "" },
  status: 200,
  error: null,
  data,
  form: null,
  /**
   * `state` and `shallow` are written by the `$app/navigation` stub's `pushState` / `replaceState`,
   * which leave `url` alone, as SvelteKit does. They are plain properties, as `url` is: a write
   * does not re-run anything that read it, unless the test calls `livePage`.
   */
  state: {} as App.PageState,
  shallow: null as { params: null; route: null; url: URL } | null,
};

export { navigating } from "./navigating.svelte.js";

export const updated = {
  current: false,
  check: () => Promise.resolve(false),
};
