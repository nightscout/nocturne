<script lang="ts">
  import Watch from "@lucide/svelte/icons/watch";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { page } from "$app/state";
  import ReadOnlyNotice from "./ReadOnlyNotice.svelte";
  import HealthSourceSelect from "./HealthSourceSelect.svelte";
  import { healthSourceScopes, healthSourceWriteScope } from "./health-sources.svelte.js";

  const permissions = $derived(page.data.effectivePermissions ?? []);
  const readsSteps = $derived(satisfiesScope(permissions, healthSourceScopes.steps));
  const readsHeartRate = $derived(satisfiesScope(permissions, healthSourceScopes.heartRate));
  const canChange = $derived(satisfiesScope(permissions, healthSourceWriteScope));
</script>

{#if readsSteps || readsHeartRate}
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <Watch class="h-5 w-5" />
        Steps and heart rate
      </CardTitle>
      <CardDescription>
        Which source a day shows when more than one source sent data for it
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-6">
      {#if readsSteps}
        <HealthSourceSelect metric="steps" {canChange} />
      {/if}
      {#if readsHeartRate}
        <HealthSourceSelect metric="heartRate" {canChange} />
      {/if}

      {#if !canChange}
        <ReadOnlyNotice>
          Only members who can manage this site's alerts and settings can change the source.
        </ReadOnlyNotice>
      {/if}

      <div class="rounded-lg border border-muted bg-muted/50 p-4">
        <p class="text-sm text-muted-foreground">
          Each day shows one source, so the same steps do not count two times. A day without data
          from the chosen source shows the next source. When you change the source, the reports of
          past days change too. Nocturne keeps the data of every source.
        </p>
      </div>
    </CardContent>
  </Card>
{/if}
