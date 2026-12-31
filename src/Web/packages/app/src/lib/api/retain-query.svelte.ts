/**
 * Runs a `$derived` that makes a remote query again as soon as its condition or its argument
 * changes, also while nothing on the page reads it, so that it lets the old query go.
 *
 * Kit keeps a query and its answer while an object that a call of it returned is alive, and a
 * `$derived` that nothing reads keeps the last one. So `$derived(id ? getX(id) : null)` that is
 * hidden before `id` is cleared shows the old answer when the same `id` comes back. With this, the
 * query is asked again, but only if the garbage collector ran in between: a page that needs a new
 * answer refreshes the query.
 *
 * A query that is only hidden does not need this. Its `$derived` holds it, and the refresh a
 * command brings reaches it.
 *
 * This does not send the request early. Kit sends it when something reads the answer.
 */
export function retainQuery(query: () => unknown): void {
  $effect(() => {
    query();
  });
}
