export interface MessageTimer {
  restart(): void;
  cancel(): void;
}

/**
 * One component's status-message timer: `restart` runs `clear` after `ms`, dropping any timer still
 * pending, so an earlier message's timer cannot clear a newer one. The pending timer is cancelled
 * when the owning component is destroyed. `cancel` drops it for a message that must stay.
 */
export function createMessageTimer(ms: number, clear: () => void): MessageTimer {
  let timer: ReturnType<typeof setTimeout> | undefined;

  $effect(() => {
    return () => clearTimeout(timer);
  });

  return {
    cancel() {
      clearTimeout(timer);
    },
    restart() {
      clearTimeout(timer);
      timer = setTimeout(clear, ms);
    },
  };
}
