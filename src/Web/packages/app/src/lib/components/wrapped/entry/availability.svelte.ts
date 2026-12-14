// Whether the viewer's year in review is open, asked once the page is idle so it never competes
// with the page's own reads. Every caller shares the one `getAvailability` query.
import { getAvailability } from "#lib/api/generated/wrappeds.generated.remote.js";
import { whenIdle } from "#lib/utils/when-idle.js";

/**
 * The open review's year and whether it is the final one, for a viewer `allowed` to read reports.
 * Call it while a component initialises: it starts an effect.
 */
export function openWrapped(allowed: () => boolean) {
  let idle = $state(false);
  $effect(() => {
    if (!allowed()) return;
    return whenIdle(() => (idle = true));
  });

  const query = $derived(idle && allowed() ? getAvailability() : null);
  const availability = $derived(query?.current);

  return {
    /**
     * Whether `year` is the answer rather than a placeholder: the viewer may not read reports, or
     * the server has answered.
     */
    get known(): boolean {
      return !allowed() || availability !== undefined || query?.error !== undefined;
    },
    /** The review's year while it is open, else null. */
    get year(): number | null {
      return availability?.available && availability.year ? availability.year : null;
    },
    /** Whether the open review's period is over, so its numbers no longer change. */
    get final(): boolean {
      return availability?.final ?? false;
    },
  };
}
