<script lang="ts">
  /** The AAPS setups of two report periods, for a person whose AAPS ever sent one. */
  import { page } from "$app/state";
  import * as Card from "#lib/components/ui/card/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { compareAidConfigurations } from "#lib/api/generated/aidConfigurations.generated.remote.js";
  import { setReportPrintPreparation } from "#lib/components/reports/print/report-print.svelte.js";
  import AidChanges from "./AidChanges.svelte";
  import AidSetupHistory from "./AidSetupHistory.svelte";

  /** A period and the first instant after it. */
  interface Period {
    from: Date;
    to: Date;
    label: string;
  }

  let { a, b }: { a: Period; b: Period } = $props();

  const canRead = $derived(satisfiesScope(page.data.effectivePermissions ?? [], "therapy.read"));
  const query = $derived(
    canRead
      ? compareAidConfigurations({
          aFrom: a.from.toISOString(),
          aTo: a.to.toISOString(),
          bFrom: b.from.toISOString(),
          bTo: b.to.toISOString(),
        })
      : null
  );
  const setups = $derived(query?.current);
  const recorded = $derived(!!setups?.a?.recorded || !!setups?.b?.recorded);
  const sides = $derived([
    { key: "a", label: a.label, askedFrom: a.from.getTime(), history: setups?.a },
    { key: "b", label: b.label, askedFrom: b.from.getTime(), history: setups?.b },
  ]);

  const simpleMode = $derived(
    sides.some(({ history }) => history?.configurations?.at(-1)?.settings?.simple_mode === true)
  );

  // Settled: a card that did not load says so on paper and does not stop the print.
  setReportPrintPreparation(async () => {
    if (query && !query.current) await Promise.allSettled([query.refresh()]);
  });
</script>

{#if query?.error || recorded}
  <Card.Root>
    <Card.Header class="pb-2">
      <Card.Title>AAPS setup</Card.Title>
      <Card.Description>
        The version, plugins, pump and dosing settings that AAPS sent in each period.
      </Card.Description>
    </Card.Header>
    <Card.Content class="space-y-6">
      {#if recorded}
        <section class="space-y-2">
          <h3 class="text-sm font-medium">Last known setup of each period</h3>
          {#if !setups?.differences}
            <p class="text-sm text-muted-foreground">
              There is no comparison, because the setup of a period is not known or is not shown to
              you.
            </p>
          {:else if setups.differences.length === 0}
            <p class="text-sm text-muted-foreground">
              The last known setup is the same in both periods.
            </p>
          {:else}
            <AidChanges
              changes={setups.differences}
              {simpleMode}
              beforeLabel={a.label}
              afterLabel={b.label}
              onlyBeforeLabel={/* @wc-include */ "Sent only in the first period"}
              onlyAfterLabel={/* @wc-include */ "Sent only in the second period"}
            />
          {/if}
        </section>
        <div class="grid gap-6 border-t border-border pt-4 @xl:grid-cols-2">
          {#each sides as side (side.key)}
            {#if side.history}
              <section class="min-w-0 space-y-3">
                <h3 class="text-sm font-medium">{side.label}</h3>
                <AidSetupHistory history={side.history} askedFrom={side.askedFrom} />
              </section>
            {/if}
          {/each}
        </div>
      {:else}
        <p class="text-sm text-muted-foreground">
          The AAPS setup did not load. Load the page again.
        </p>
      {/if}
    </Card.Content>
  </Card.Root>
{/if}
