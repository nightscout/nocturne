import { isRedirect } from "@sveltejs/kit";

/**
 * What a read came to, for a load that must not fail with it: the page shows a refused read as its
 * own error state. A redirect is not a failed read (a 401 sends the reader to sign in), so it is
 * thrown on.
 */
export async function settled<T>(read: PromiseLike<T>): Promise<{ value?: T; error?: unknown }> {
  try {
    return { value: await read };
  } catch (error) {
    if (isRedirect(error)) throw error;
    return { error };
  }
}
