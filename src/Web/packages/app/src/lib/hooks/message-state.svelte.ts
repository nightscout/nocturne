import type { IconArtworkSource } from "water-ui";
import { createMessageTimer } from "./message-timer.svelte.js";

export type Message =
  | { kind: "success"; text: string; wash?: boolean; icon?: IconArtworkSource }
  | { kind: "error"; text: string };

export interface SuccessOptions {
  wash?: boolean;
  icon?: IconArtworkSource;
}

export interface MessageState {
  readonly current: Message | null;
  success(text: string, options?: SuccessOptions): void;
  error(text: string): void;
  clear(): void;
}

/**
 * One component's status message. A success clears itself after `clearAfterMs`; an error stays
 * until another message replaces it or `clear` runs. Each message replaces the one before, so an
 * earlier success's timer cannot clear a newer message. Create it while the owning component
 * initialises: the pending timer is dropped when that component is destroyed.
 */
export function createMessageState({ clearAfterMs }: { clearAfterMs: number }): MessageState {
  let current = $state<Message | null>(null);
  const timer = createMessageTimer(clearAfterMs, () => {
    current = null;
  });

  return {
    get current() {
      return current;
    },
    success(text, options) {
      current = { kind: "success", text, ...options };
      timer.restart();
    },
    error(text) {
      timer.cancel();
      current = { kind: "error", text };
    },
    clear() {
      timer.cancel();
      current = null;
    },
  };
}
