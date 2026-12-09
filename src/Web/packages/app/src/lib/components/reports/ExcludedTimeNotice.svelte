<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { getExcludedTime } from "#lib/api/generated/statistics.generated.remote.js";
  import { duration } from "#lib/components/reports/erroneous-readings/format.js";
  import { plural } from "#lib/utils/plural.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import EyeOff from "@lucide/svelte/icons/eye-off";

  let {
    from,
    to,
    class: className = "",
  }: { from: Date; to: Date; class?: string } = $props();

  // The spans are glucose data, so a caller without glucose read sees no note rather than an error.
  const canRead = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "glucose.read")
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
</script>

{#if excluded && (excluded.minutes ?? 0) > 0}
  <Alert.Root variant="info" class={className} data-testid="excluded-time">
    <EyeOff />
    <Alert.Title>
      Statistics do not use {duration(excluded.minutes ?? 0)} of this report period
    </Alert.Title>
    <Alert.Description>
      <p>
        {plural(excluded.periods ?? 0, [
          "One part of the period is marked as not accurate, or the sensor flagged its readings.",
          "# parts of the period are marked as not accurate, or the sensor flagged their readings.",
        ])}
        The figures in this report do not use these readings. Nocturne keeps them.
        <a
          class="underline print:no-underline"
          href={resolve(
            "/(authenticated)/reports/data-quality/erroneous-readings"
          )}
        >
          See erroneous readings
        </a>
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}
