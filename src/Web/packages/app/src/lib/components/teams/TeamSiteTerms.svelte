<script lang="ts">
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import { formatList, formatMediumDate } from "#lib/utils/formatting.js";
  import type { TeamSiteAccess } from "@nocturne/api-client";

  let { site }: { site: TeamSiteAccess } = $props();
</script>

<span>
  Roles: {formatList(site.roleNames ?? [])}
  · {site.limitTo24Hours ? "Only the last 24 hours" : "All history"}
  ·
  {#if site.accessEndsAt && site.hasEnded}
    Access ended {formatMediumDate(accessEndDate(site.accessEndsAt))}
  {:else if site.hasEnded}
    Access ended
  {:else if site.accessEndsAt}
    Access ends {formatMediumDate(accessEndDate(site.accessEndsAt))}
  {:else}
    Access does not end
  {/if}
</span>
