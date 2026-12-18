<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { getExcludedTime } from "#lib/api/generated/statistics.generated.remote.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { visibleReportCategories } from "#lib/navigation/report-navigation.svelte.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import EyeOff from "@lucide/svelte/icons/eye-off";

  let { from, to, class: className = "" }: { from: Date; to: Date; class?: string } = $props();

  // The spans are glucose data, so a caller without glucose read sees no note rather than an error.
  const canRead = $derived(satisfiesScope(page.data.effectivePermissions ?? [], "glucose.read"));
  const canOpenDataQuality = $derived(
    visibleReportCategories({
      grantedScopes: page.data.effectivePermissions ?? [],
      anonymous: !page.data.user,
    }).some((c) => c.reports.some((r) => r.href === "/reports/data-quality"))
  );
  const query = $derived(
    canRead
      ? getExcludedTime({
          startDate: from.toISOString(),
          endDate: to.toISOString(),
        })
      : null
  );
  const excluded = $derived(query?.current);
  const minutes = $derived(excluded?.minutes ?? 0);
  // A span that exists never reads "0m", as formatElapsedDuration words it.
  // @wc-include
  const duration = $derived(minutes < 1 ? "< 1m" : formatMinutesDuration(minutes));
</script>

{#if excluded && minutes > 0}
  <Alert.Root variant="info" class={className} data-testid="excluded-time">
    <EyeOff />
    <Alert.Title>
      Statistics do not use {duration} of this report period
    </Alert.Title>
    <Alert.Description>
      <p>
        {plural(excluded.periods ?? 0, [
          "One part of the period has readings that a person or the sensor marked as not accurate.",
          "# parts of the period have readings that a person or the sensor marked as not accurate.",
        ])}
        The figures in this report do not use these readings. Nocturne keeps them.
        {#if canOpenDataQuality}
          <a
            class="underline print:no-underline"
            href={resolve("/(authenticated)/reports/data-quality")}
          >
            See data quality
          </a>
        {/if}
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}
