/**
 * What a read came to, for a server render that must not fail with it: a component that awaits a query at its top
 * level throws the query's rejection out of the render, and takes the page with it.
 */
export async function settled<T>(read: PromiseLike<T>): Promise<{ value?: T; error?: unknown }> {
  try {
    return { value: await read };
  } catch (error) {
    return { error };
  }
}
