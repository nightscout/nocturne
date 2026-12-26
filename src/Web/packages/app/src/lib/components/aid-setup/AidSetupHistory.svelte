<script lang="ts">
  /**
   * The AAPS setups of a range, newest first, with what each changed and the times with no known
   * setup.
   */
  import type { AidConfigurationDto, AidConfigurationHistory } from "#lib/api/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import AidChanges from "./AidChanges.svelte";
  import AidSetupDetails from "./AidSetupDetails.svelte";

  let { history }: { history: AidConfigurationHistory } = $props();

  const PAGE = 20;
  let shown = $state(PAGE);

  type Row = { key: string; at: number; end: number; configuration?: AidConfigurationDto };

  const rows = $derived(
    [
      ...(history.configurations ?? []).map((configuration): Row => ({
        key: `setup-${configuration.mills}`,
        at: configuration.mills ?? 0,
        end: configuration.knownUntilMills ?? 0,
        configuration,
      })),
      ...(history.unknown ?? []).map((gap): Row => ({
        key: `unknown-${gap.from}`,
        at: gap.from ?? 0,
        end: gap.to ?? 0,
      })),
    ].sort((a, b) => b.at - a.at)
  );

  const zone = $derived(reportTimeZone());
  const at = (mills: number) => formatMediumDateTime(mills, zone);
</script>

{#if rows.length === 0}
  <p class="text-sm text-muted-foreground">
    You can see only the last 24 hours. This range is before that.
  </p>
{:else}
  <ol class="space-y-4">
    {#each rows.slice(0, shown) as row (row.key)}
      <li class="space-y-2 border-l-2 border-border pl-3">
        {#if row.configuration}
          {@const setup = row.configuration}
          <div>
            <p class="text-sm font-medium">
              AAPS {setup.version ?? ""}
              {#if setup.pump}
                <span class="font-normal text-muted-foreground">· {setup.pump}</span>
              {/if}
            </p>
            <p class="text-xs text-muted-foreground tabular-nums">
              {#if row.end >= (history.to ?? 0)}
                From {at(row.at)}
              {:else}
                {at(row.at)} – {at(row.end)}
              {/if}
            </p>
          </div>
          {#if setup.changes}
            <AidChanges
              changes={setup.changes}
              beforeLabel={/* @wc-include */ "Before"}
              afterLabel={/* @wc-include */ "After"}
              onlyBeforeLabel={/* @wc-include */ "AAPS stopped sending"}
              onlyAfterLabel={/* @wc-include */ "AAPS started to send"}
            />
          {/if}
          <details>
            <DisclosureSummary size="xs">All settings</DisclosureSummary>
            <AidSetupDetails configuration={setup} />
          </details>
        {:else}
          <p class="text-sm font-medium text-muted-foreground">Setup not known</p>
          <p class="text-xs text-muted-foreground tabular-nums">{at(row.at)} – {at(row.end)}</p>
          <p class="text-xs text-muted-foreground">
            Nocturne did not get the AAPS setup in this time.
          </p>
        {/if}
      </li>
    {/each}
  </ol>
  {#if rows.length > shown}
    <Button variant="outline" size="sm" class="mt-4" onclick={() => (shown += PAGE)}>
      Show more
    </Button>
  {/if}
{/if}
