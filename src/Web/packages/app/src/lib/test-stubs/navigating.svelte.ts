/**
 * Stand-in for `$app/state`'s `navigating`, which the `$app/state` alias stub (`app-state.ts`)
 * exports. A test sets its `to` and `type` through `navigation`, and like the real one it is
 * reactive.
 */
export const navigation = $state<{ to: object | null; type?: string | null }>({ to: null });

export const navigating = {
  get to(): object | null {
    return navigation.to;
  },
  get type(): string | null {
    return navigation.type ?? null;
  },
};
