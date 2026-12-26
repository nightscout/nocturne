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

  interface Props {
    history: AidConfigurationHistory;
    /** The start of the range asked for, in Unix milliseconds. The history can start later. */
    askedFrom: number;
  }

  let { history, askedFrom }: Props = $props();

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

  const hasGap = (row: Row) =>
    (history.unknown ?? []).some((gap) => (gap.from ?? 0) > row.at && (gap.to ?? 0) <= row.end);

  const inSimpleMode = (setup: AidConfigurationDto) =>
    setup.settings?.simple_mode === true ||
    (setup.changes ?? []).some((c) => c.setting === "simple_mode" && c.before === true);

  const zone = $derived(reportTimeZone());
  const at = (mills: number) => formatMediumDateTime(mills, zone);
</script>

{#if rows.length === 0}
  <p class="text-sm text-muted-foreground">
    {#if (history.from ?? 0) < askedFrom}
      This range is in the future.
    {:else}
      You can see only the last 24 hours. This range is before that.
    {/if}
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
            {#if hasGap(row)}
              <p class="text-xs text-muted-foreground">Part of this time is not known.</p>
            {/if}
          </div>
          {#if setup.changes}
            <AidChanges
              changes={setup.changes}
              simpleMode={inSimpleMode(setup)}
              beforeLabel={/* @wc-include */ "Before"}
              afterLabel={/* @wc-include */ "After"}
              onlyBeforeLabel={/* @wc-include */ "No longer recorded"}
              onlyAfterLabel={/* @wc-include */ "Newly recorded"}
            />
          {/if}
          <details class="print:hidden">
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
  {#if (history.from ?? 0) > askedFrom}
    <p class="mt-4 text-xs text-muted-foreground">
      This list starts at {at(history.from ?? 0)}. The time before that is not shown.
    </p>
  {/if}
  {#if rows.length > shown}
    <p class="mt-4 hidden text-xs text-muted-foreground print:block">
      Older entries are not on this page.
    </p>
    <Button variant="outline" size="sm" class="mt-4 print:hidden" onclick={() => (shown += PAGE)}>
      Show more
    </Button>
  {/if}
{/if}
