/**
 * `$app/server` as a test stands in for it when a hand-written remote function calls a generated
 * one on the server: a query or command is its handler (no form), a query call runs only once
 * awaited and carries the `refresh` that a generated command's invalidation reads, and `requested`
 * has nothing to refresh.
 */
export function appServerStub(getRequestEvent: () => unknown) {
  const handlerOf = (args: unknown[]) => args.at(-1) as (...input: unknown[]) => unknown;
  return {
    getRequestEvent,
    query:
      (...args: unknown[]) =>
      (...input: unknown[]) => ({
        then: (...settle: Parameters<Promise<unknown>["then"]>) =>
          Promise.resolve(handlerOf(args)(...input)).then(...settle),
        refresh: async () => {},
      }),
    command: (...args: unknown[]) => handlerOf(args),
    requested: () => ({ refreshAll: async () => {} }),
  };
}
