import { SvelteSet } from "svelte/reactivity";
import { isSoundOnThisBrowser } from "./alarm-sounds.js";

/**
 * Tracks which of the sounds that alarm profiles name are not on this browser. Call it while a
 * component initialises. `version` changes when the sounds this browser holds change.
 */
export function trackMissingSounds(
  soundIds: () => (string | null | undefined)[],
  version: () => number = () => 0
): { isMissing: (soundId: string | null | undefined) => boolean } {
  const missing = new SvelteSet<string>();

  $effect(() => {
    version();
    const ids = soundIds()
      .filter((id): id is string => id != null)
      .filter((id, index, all) => all.indexOf(id) === index);
    let stale = false;
    void Promise.all(ids.map(async (id) => ((await isSoundOnThisBrowser(id)) ? null : id))).then(
      (results) => {
        if (stale) return;
        missing.clear();
        for (const id of results) if (id !== null) missing.add(id);
      }
    );
    return () => {
      stale = true;
    };
  });

  return { isMissing: (soundId) => soundId != null && missing.has(soundId) };
}
