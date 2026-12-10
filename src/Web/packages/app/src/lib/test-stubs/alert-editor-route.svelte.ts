import { SvelteURL } from "svelte/reactivity";

export { navigating } from "./navigating.svelte.js";

const route = $state<{
  params: Record<string, string>;
  data: Record<string, unknown>;
}>({
  params: {},
  data: {},
});

/**
 * A `$app/state` page whose `params` and `data` are reactive, so a test can
 * switch the open rule.
 */
export const page = {
  url: new SvelteURL("http://localhost"),
  route: { id: "" },
  status: 200,
  error: null,
  form: null,
  state: {} as App.PageState,
  get params(): Record<string, string> {
    return route.params;
  },
  get data(): Record<string, unknown> {
    return route.data;
  },
  set data(value: Record<string, unknown>) {
    route.data = value;
  },
};

export const updated = {
  current: false,
  check: () => Promise.resolve(false),
};
