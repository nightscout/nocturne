<script lang="ts">
  /**
   * What two AAPS setups have other than each other. A value that only one of them holds is listed
   * apart.
   */
  import type { AidConfigurationChange } from "#lib/api/index.js";
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import SimpleModeNote from "./SimpleModeNote.svelte";
  import { aidChangeLabel, aidValueText } from "./aid-setup-labels.svelte.js";

  interface Props {
    changes: AidConfigurationChange[];
    beforeLabel: string;
    afterLabel: string;
    /** Whether AAPS was in simple mode in either setup. */
    simpleMode: boolean;
    /** The heading of the values that only the first setup holds. */
    onlyBeforeLabel: string;
    /** The heading of the values that only the second setup holds. */
    onlyAfterLabel: string;
  }

  let { changes, beforeLabel, afterLabel, simpleMode, onlyBeforeLabel, onlyAfterLabel }: Props =
    $props();

  const changed = $derived(changes.filter((c) => c.before != null && c.after != null));
  const oneSided = $derived(
    [
      {
        label: onlyBeforeLabel,
        changes: changes.filter((c) => c.after == null),
        value: (c: AidConfigurationChange): unknown => c.before,
      },
      {
        label: onlyAfterLabel,
        changes: changes.filter((c) => c.before == null),
        value: (c: AidConfigurationChange): unknown => c.after,
      },
    ].filter((side) => side.changes.length > 0)
  );

  const keyOf = (c: AidConfigurationChange) => c.setting ?? c.part;
</script>

{#if simpleMode && changes.length > 0}
  <SimpleModeNote />
{/if}
{#if changed.length > 0}
  <table class="w-full text-sm">
    <thead>
      <tr class="border-b border-border text-2xs text-muted-foreground">
        <th scope="col" class="py-1 text-left font-normal">Setting</th>
        <th scope="col" class="py-1 pl-3 text-right font-normal">{beforeLabel}</th>
        <th scope="col" class="py-1 pl-3 text-right font-normal">{afterLabel}</th>
      </tr>
    </thead>
    <tbody>
      {#each changed as change (keyOf(change))}
        <tr class="border-b border-border/60 tabular-nums">
          <th scope="row" class="py-1 text-left font-normal">{aidChangeLabel(change)}</th>
          <td class="py-1 pl-3 text-right">{aidValueText(change.before, change.setting)}</td>
          <td class="py-1 pl-3 text-right font-semibold">
            {aidValueText(change.after, change.setting)}
          </td>
        </tr>
      {/each}
    </tbody>
  </table>
{/if}

{#each oneSided as side (side.label)}
  <details class="text-sm">
    <DisclosureSummary size="xs">{side.label} ({side.changes.length})</DisclosureSummary>
    <dl class="mt-1">
      {#each side.changes as change (keyOf(change))}
        <div class="flex justify-between gap-3 border-b border-border/60 py-1 tabular-nums">
          <dt>{aidChangeLabel(change)}</dt>
          <dd class="m-0 text-right">{aidValueText(side.value(change), change.setting)}</dd>
        </div>
      {/each}
    </dl>
  </details>
{/each}
