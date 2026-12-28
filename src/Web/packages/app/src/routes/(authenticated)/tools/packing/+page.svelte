<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { Card, CardContent } from "#lib/components/ui/card/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Luggage from "@lucide/svelte/icons/luggage";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Activity from "@lucide/svelte/icons/activity";
  import Cpu from "@lucide/svelte/icons/cpu";
  import TestTube from "@lucide/svelte/icons/test-tube";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import Info from "@lucide/svelte/icons/info";
  import ListChecks from "@lucide/svelte/icons/list-checks";
  import SupplyCategory from "#lib/components/tools/packing/supply-category.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { categories } from "#lib/components/tools/packing/packing-config.js";
  import { getPackingHints } from "./packing.remote";
  import { encodePackingEntries, type PackingEntry } from "./packing-link.js";
  import { plural } from "#lib/utils/plural.js";

  const hintsQuery = getPackingHints();
  const hints = $derived(hintsQuery.current);
  let tripDays = $state(7);
  let enteredTdd = $state<number | null>(null);

  const avgTdd = $derived(enteredTdd && enteredTdd > 0 ? enteredTdd : (hints?.avgTdd ?? null));
  const doseHistoryFailed = $derived(hints?.doseHistoryFailed || hintsQuery.error != null);
  const doseHistoryRead = $derived(hints !== undefined || doseHistoryFailed);

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const iconMap: Record<string, any> = {
    Syringe,
    Activity,
    Cpu,
    TestTube,
    ShieldAlert,
  };

  // Track item states per category
  let categoryStates: Array<Array<{ enabled: boolean; quantity: number }>> = $state(
    categories.map((cat) =>
      cat.items.map((item) => ({
        enabled: item.defaultEnabled,
        quantity: 0,
      }))
    )
  );

  function generateList() {
    const items: PackingEntry[] = [];

    categories.forEach((cat, ci) => {
      cat.items.forEach((item, ii) => {
        const state = categoryStates[ci]?.[ii];
        if (state?.enabled && state.quantity > 0) {
          items.push({ c: cat.id, i: item.id, q: state.quantity });
        }
      });
    });

    const encoded = encodePackingEntries(items);
    goto(resolve(`tools/packing/list?d=${encodeURIComponent(encoded)}`));
  }

  const totalItems = $derived(
    categoryStates.reduce(
      (sum, cat) => sum + cat.reduce((s, item) => s + (item.enabled ? item.quantity : 0), 0),
      0
    )
  );
</script>

<div class="@container container mx-auto p-6 max-w-3xl space-y-5">
  <!-- Header with inline trip duration -->
  <div class="flex flex-col gap-4 @sm:flex-row @sm:items-end @sm:justify-between">
    <div>
      <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2">
        <Luggage class="h-6 w-6" />
        Packing calculator
      </h1>
      <p class="text-muted-foreground text-sm">
        Configure what you need, then generate a shareable packing list.
      </p>
    </div>
    <div class="flex items-center gap-2">
      <Label class="whitespace-nowrap">Trip</Label>
      <Input type="number" bind:value={tripDays} min={1} max={365} step={1} class="w-20" />
      <span class="text-sm text-muted-foreground">days</span>
    </div>
  </div>

  {#if doseHistoryRead}
    <div class="flex items-start gap-2 rounded-lg border border-border bg-muted/50 p-3 text-sm">
      <Info class="h-4 w-4 mt-0.5 text-muted-foreground shrink-0" />
      <div class="space-y-2 text-muted-foreground">
        {#if hints?.avgTdd}
          <p>
            Your average insulin use is
            <span class="font-semibold text-foreground">~{hints.avgTdd}u/day</span>.
            {plural(hints.completeDays, [
              "This average uses # complete day from the 14 days before today.",
              "This average uses # complete days from the 14 days before today.",
            ])}
          </p>
          <p>To use a different number, enter your average total daily dose.</p>
        {:else}
          <p>
            {#if doseHistoryFailed}
              Could not read your dose history.
            {:else if hints?.timeZoneUnavailableReason}
              <TimeZoneNote reason={hints.timeZoneUnavailableReason}>
                This tool cannot calculate your average total daily dose.
              </TimeZoneNote>
            {:else}
              There is no dose history for a complete day in the 14 days before today.
            {/if}
          </p>
          <p>
            Enter your average total daily dose. Without it, the list does not include insulin pens
            or vials.
          </p>
        {/if}
        <div class="flex items-center gap-2">
          <Label for="average-tdd">Average total daily dose</Label>
          <Input
            id="average-tdd"
            type="number"
            bind:value={enteredTdd}
            min={1}
            step="any"
            class="w-24"
          />
          <span>u/day</span>
        </div>
      </div>
    </div>
  {/if}

  <!-- Category Cards -->
  {#each categories as category, ci (category.id)}
    <SupplyCategory
      config={category}
      icon={iconMap[category.icon]}
      {tripDays}
      {avgTdd}
      renewalIntervals={hints?.renewalIntervals ?? []}
      bind:itemStates={categoryStates[ci]}
    />
  {/each}

  <!-- Generate Button -->
  <Card variant="primary">
    <CardContent class="pt-6 flex flex-col items-center gap-3 text-center">
      <p class="text-sm text-muted-foreground">
        {#if !doseHistoryRead}
          Wait until your dose history loads.
        {:else if totalItems > 0}
          {plural(totalItems, [
            "# item across your selected supplies",
            "# items across your selected supplies",
          ])}
        {:else}
          Enable some supplies above to generate your list
        {/if}
      </p>
      <Button size="lg" disabled={!doseHistoryRead || totalItems === 0} onclick={generateList}>
        <ListChecks class="h-4 w-4" />
        Generate packing list
      </Button>
    </CardContent>
  </Card>
</div>
