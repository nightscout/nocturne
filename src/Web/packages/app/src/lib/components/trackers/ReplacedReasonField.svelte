<script lang="ts">
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import type { CompletionReason, TrackerInstanceDto } from "#lib/api/index.js";
  import { formatDayTime } from "#lib/utils/formatting.js";
  import { completionReasonLabel, completionReasonsFor } from "./completion-reasons.svelte";

  interface Props {
    /** The run the start completes. */
    run: TrackerInstanceDto;
    /** The reason the server stores when none is chosen. */
    inferred: CompletionReason;
    /** The reason the person chose, undefined until they do. */
    chosen: CompletionReason | undefined;
  }

  let { run, inferred, chosen = $bindable() }: Props = $props();

  const id = $props.id();
  // The inferred reason is not always one the category offers, for example an early battery change.
  const reasons = $derived([...new Set([inferred, ...completionReasonsFor(run.category)])]);
</script>

<div class="space-y-2" data-testid="replaced-reason">
  <Label for={id}>Completion reason for the running tracker</Label>
  <Select.Root
    type="single"
    bind:value={
      () => chosen ?? inferred, (value) => (chosen = reasons.find((reason) => reason === value))
    }
  >
    <Select.Trigger {id}>{completionReasonLabel(chosen ?? inferred)}</Select.Trigger>
    <Select.Content>
      {#each reasons as reason (reason)}
        <Select.Item value={reason} label={completionReasonLabel(reason)} />
      {/each}
    </Select.Content>
  </Select.Root>
  <p class="text-2xs text-muted-foreground">
    This start completes {run.definitionName}, started {formatDayTime(run.startedAt!)}.
  </p>
</div>
