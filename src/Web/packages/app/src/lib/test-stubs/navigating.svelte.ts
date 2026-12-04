/**
 * Stand-in for `$app/state`'s `navigating`, which the `$app/state` alias stub
 * (`app-state.ts`) exports. A test sets its `to` through `navigation.to`, and
 * like the real one it is reactive.
 */
export const navigation = $state<{ to: object | null }>({ to: null });

export const navigating = {
  get to(): object | null {
    return navigation.to;
  },
};
