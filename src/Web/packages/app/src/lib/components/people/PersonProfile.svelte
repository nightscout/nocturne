<!--
  A person's glucose by hour of the day over a period, for the panel: the review's own figures in the Review lens, and a
  read of the person's default period in the Now lens.
-->
<script lang="ts">
  import { getPersonReview } from "#lib/api/generated/myTenants.generated.remote.js";
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { bgLabel } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import LimitedData from "./LimitedData.svelte";
  import ReviewNotice from "./ReviewNotice.svelte";
  import ReviewProfile from "./ReviewProfile.svelte";
  import {
    DEFAULT_REVIEW_DAYS,
    reviewCell,
    type ReviewDays,
    type ReviewState,
  } from "./review-lens.js";

  interface Props {
    person: TenantOverviewItem;
    /** The review the list shows, in the Review lens: the panel states the same period and figures. */
    review?: ReviewState;
    /** The period of `review`. */
    days?: ReviewDays;
  }

  const { person, review, days: lensDays = DEFAULT_REVIEW_DAYS }: Props = $props();

  const days = $derived(review ? lensDays : DEFAULT_REVIEW_DAYS);
  const query = $derived(
    !review && person.tenantId
      ? getPersonReview({ tenantId: person.tenantId, days: DEFAULT_REVIEW_DAYS })
      : null
  );
  const own = $derived<ReviewState>(
    !query || query.error
      ? { status: "failed" }
      : query.current
        ? { status: "ready", response: query.current, days: DEFAULT_REVIEW_DAYS, refreshing: false }
        : { status: "loading" }
  );
  const source = $derived(review ?? own);
  const cell = $derived(
    reviewCell(
      source,
      source.status === "ready"
        ? source.response.people?.find((entry) => entry.tenantId === person.tenantId)
        : undefined
    )
  );
  const profile = $derived(cell.kind === "figures" ? cell.statistics.hourlyProfile : undefined);
  // An hour with too few readings holds no figure, so a profile can have no hour to draw.
  const drawable = $derived(!!profile?.p50?.some((value) => value != null));
</script>

<section class="space-y-2 p-4" data-testid="person-profile">
  <div class="flex items-baseline justify-between gap-2">
    <h3 class="text-sm font-semibold">Glucose by hour</h3>
    <span class="text-xs text-muted-foreground" data-testid="person-profile-period">
      Last {plural(days, ["# day", "# days"])} · {bgLabel()}
    </span>
  </div>
  {#if cell.kind === "figures"}
    {#if profile && drawable}
      {#if cell.statistics.lowWear}
        <LimitedData />
      {/if}
      <ReviewProfile
        {profile}
        thresholds={cell.thresholds}
        limited={cell.statistics.lowWear ?? false}
        size="full"
        class="h-44 w-full"
      />
    {:else}
      <p class="text-sm text-muted-foreground" data-testid="person-profile-none">
        Not enough readings in this period.
      </p>
    {/if}
  {:else if cell.kind === "read-failed"}
    <div class="space-y-2">
      <p class="text-sm text-muted-foreground" data-testid="person-profile-failed">
        The statistics did not load.
      </p>
      {#if query}
        <Button variant="outline" size="sm" onclick={() => query.refresh()}>Try again</Button>
      {/if}
    </div>
  {:else}
    <ReviewNotice {cell} />
  {/if}
</section>
