import { SvelteSet } from "svelte/reactivity";

/** Excursion ids are unique, so the oldest can go once an alarm is long closed. */
const KEPT = 50;

/** Alert ids this browser keeps under a key, in the storage that sets how long it keeps them. */
export interface RememberedIds {
  has(id: string): boolean;
  add(...ids: string[]): void;
}

function load(storage: Storage | null, key: string): string[] {
  try {
    const parsed: unknown = JSON.parse(storage?.getItem(key) ?? "[]");
    return Array.isArray(parsed) ? parsed.filter((id) => typeof id === "string") : [];
  } catch (err) {
    if (err instanceof SyntaxError) return [];
    throw err;
  }
}

/** Null on the server, and in a browser that refuses this page its storage. */
function open(storage: () => Storage): Storage | null {
  if (typeof window === "undefined") return null;
  try {
    return storage();
  } catch (err) {
    if (err instanceof DOMException) return null;
    throw err;
  }
}

/** Without storage, or once it is full, the ids last as long as the page. */
export function rememberedIds(key: string, storage: () => Storage): RememberedIds {
  const store = open(storage);
  const ids = new SvelteSet<string>(load(store, key));
  return {
    has: (id) => ids.has(id),
    add: (...added) => {
      for (const id of added) ids.add(id);
      try {
        store?.setItem(key, JSON.stringify([...ids].slice(-KEPT)));
      } catch (err) {
        console.warn("The alerts this browser has handled were not stored", err);
      }
    },
  };
}
