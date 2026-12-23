import { isRefusal } from "#lib/forms/submit-error.js";

/**
 * What a read answered: its value; `refused` for a refusal, which a share or a caller without the
 * scope gets by design; or null for a failure, which it logs.
 */
export async function answerOf<T>(name: string, read: Promise<T>, refused: T): Promise<T | null> {
  try {
    return await read;
  } catch (error) {
    if (isRefusal(error)) return refused;
    console.error(`Failed to load ${name}:`, error);
    return null;
  }
}
