// eslint-disable-next-line svelte/prefer-svelte-reactivity -- only holds references, nothing reads it
const read = new Set<object>();

/**
 * `query`, kept while the `$derived`, effect or template that calls this reads it.
 *
 * Kit drops a query once every object a call of it returned is garbage collected, and an answer
 * that comes later reaches nobody: what reads `.current` keeps its last value, `undefined`. A
 * `$derived` holds its value and not what it read on the way, so `$derived(getX().current)` loses
 * the query. A query in a variable of the component, or in a `$derived` of its own, is held
 * already. The lint rule `query/no-unheld-query` finds the rest.
 *
 * Outside a reactive read this holds nothing. Neither does it for a page that an `await` in the
 * markup keeps on screen while the `$derived` already runs for a newer argument.
 */
export function held<T extends object>(query: T): T {
  if (!$effect.tracking()) return query;
  try {
    // An effect and not `createSubscriber`: that one marks its reader dirty when it stops, and two
    // batches an `await` holds open then run the reader for each other without end.
    $effect.pre(() => {
      read.add(query);
      return () => void read.delete(query);
    });
  } catch {
    // Svelte refuses an effect in a derived that no component or effect owns.
  }
  return query;
}
