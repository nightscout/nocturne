import type { Component } from "svelte";

// eslint-disable-next-line @typescript-eslint/no-explicit-any -- any props, exports and bindings; the loaded component keeps its own
export type AnyComponent = Component<any, any, any>;

export interface LazyComponent<C extends AnyComponent> {
  /** Whether the component is wanted open. Bind the rendered component's `open` to it. */
  open: boolean;
  /** The loaded component, or null until the first import resolves. */
  readonly component: C | null;
}

export interface LazyComponentOptions {
  /**
   * Runs once the last retry has failed and `open` has dropped to false. An owner whose own state
   * says the component is wanted, and would not write it again, answers it here.
   */
  onGiveUp?: () => void;
}

const RETRY_DELAYS_MS = [1000, 2000, 4000];

/**
 * Imports a component the first time `open` turns true and keeps it loaded, so a dialog rendered
 * from it keeps its close transition. Nothing renders while the chunk loads.
 *
 * A rejected import is logged and, while `open` is still wanted, retried after each delay in
 * {@link RETRY_DELAYS_MS}. Only when the last retry fails does `open` drop back to false, and then
 * {@link LazyComponentOptions.onGiveUp} runs. Closing or the owner's destruction cancels a pending
 * retry, and the next open starts a fresh round. A close counts when it is written, so a close and
 * an open before the next flush still restart it.
 *
 * Call during component initialization: the import runs from an `$effect`.
 */
export function lazyComponent<C extends AnyComponent>(
  loader: () => Promise<{ default: C }>,
  options: LazyComponentOptions = {}
): LazyComponent<C> {
  let open = $state(false);
  let component = $state.raw<C | null>(null);
  let loading = false;
  let cancelled = false;
  let failures = 0;
  let retry: ReturnType<typeof setTimeout> | undefined;

  function cancelRetry() {
    clearTimeout(retry);
    retry = undefined;
  }

  function load() {
    loading = true;
    loader().then(
      (module) => {
        loading = false;
        if (cancelled) return;
        failures = 0;
        component = module.default;
      },
      (error: unknown) => {
        loading = false;
        if (cancelled) return;
        console.error("[lazyComponent] Failed to load component", error);
        if (!open) return;
        if (failures < RETRY_DELAYS_MS.length) {
          retry = setTimeout(() => {
            retry = undefined;
            load();
          }, RETRY_DELAYS_MS[failures++]);
          return;
        }
        failures = 0;
        open = false;
        options.onGiveUp?.();
      }
    );
  }

  // Tracks nothing, so its teardown runs only when the owner is destroyed.
  $effect(() => () => {
    cancelled = true;
    cancelRetry();
  });

  $effect(() => {
    if (!open || component || loading) return;
    load();
  });

  return {
    get open() {
      return open;
    },
    set open(value: boolean) {
      if (!value) {
        cancelRetry();
        failures = 0;
      }
      open = value;
    },
    get component() {
      return component;
    },
  };
}
