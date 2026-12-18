<script lang="ts">
  import { DashboardVisibility } from "#lib/api/index.js";
  import { visibilityLabel } from "#lib/clock-builder/labels.svelte.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import type { TrackerDraft } from "./draft";

  interface Props {
    /** Edited in place. */
    draft: TrackerDraft;
  }

  let { draft = $bindable() }: Props = $props();
</script>

<div class="space-y-2">
  <Label for="dashboardVisibility">Dashboard visibility</Label>
  <Select.Root type="single" bind:value={draft.dashboardVisibility}>
    <Select.Trigger id="dashboardVisibility"
      >{visibilityLabel(draft.dashboardVisibility)}</Select.Trigger
    >
    <Select.Content>
      {#each Object.values(DashboardVisibility) as option (option)}
        <Select.Item value={option} label={visibilityLabel(option)} />
      {/each}
    </Select.Content>
  </Select.Root>
  <p class="text-xs text-muted-foreground">When to show this tracker as a pill on the dashboard</p>
</div>
