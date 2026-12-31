import { createSubscriber } from "svelte/reactivity";

const read = new Set<object>();

/**
 * `query`, kept for as long as the `$derived`, effect or template that calls this reads it.
 *
 * Kit drops a query once every object a call of it returned is garbage collected, and an answer
 * that comes later reaches nobody: what reads `.current` keeps its last value, `undefined`. A
 * `$derived` holds its value and not what it read on the way, so `$derived(getX().current)` loses
 * the query. A query in a variable of the component is held already, and so is one in a `$derived`
 * of its own while that is read (`retainQuery` keeps it longer). The lint rule
 * `query/no-unheld-query` finds the rest.
 */
export function held<T extends object>(query: T): T {
  createSubscriber(() => {
    read.add(query);
    return () => void read.delete(query);
  })();
  return query;
}
