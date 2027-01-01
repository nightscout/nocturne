<script lang="ts">
  import { replaceState } from "$app/navigation";
  import { getCoachMarkContext } from "@nocturne/coach";
  import { beforeNavigate } from "$app/navigation";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { withoutQueryParam } from "#lib/navigation/query-param.js";

  const ctx = getCoachMarkContext();

  // On navigation, clear quiet mode so organic sequences can fire on new pages
  beforeNavigate(() => {
    ctx.clearQuiet();
  });

  // React to coach param in URL
  $effect(() => {
    const address = shownAddress();
    const coachParam = address.searchParams.get("coach");
    const url = withoutQueryParam(address, "coach");
    if (coachParam && url) {
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL minus one param, already resolved
      replaceState(url, {});

      // Start the sequence (slight delay to let page elements mount)
      setTimeout(() => {
        ctx.startSequence(coachParam);
      }, 100);
    }
  });
</script>
