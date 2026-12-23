<script lang="ts">
  import { untrack } from "svelte";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { TextareaAutosize } from "#lib/components/ui/textarea/index.js";
  import { correctInstance } from "#lib/api/generated/trackers.generated.remote.js";
  import type {
    TrackerDefinitionDto,
    TrackerInstanceDto,
    TrackerPresetDto,
  } from "#lib/api/index.js";
  import { useToastSubmission } from "#lib/forms/index.js";
  import { formatDayTime } from "#lib/utils/formatting.js";

  interface Props {
    /** The run to correct. Mount the dialog again for another run. */
    run: TrackerInstanceDto;
    definitions: TrackerDefinitionDto[];
    presets: TrackerPresetDto[];
    onClose: () => void;
  }

  let { run, definitions, presets, onClose }: Props = $props();

  let definitionId = $state(untrack(() => run.definitionId));
  let startNotes = $state(untrack(() => run.startNotes ?? ""));
  let completionNotes = $state(untrack(() => run.completionNotes ?? ""));
  let presetId = $state<string>();
  const submission = useToastSubmission("Failed to save the changes");

  // The server moves only a completed run, and only within its category and mode.
  const mode = $derived(definitions.find((d) => d.id === run.definitionId)?.mode);
  const offered = $derived(
    run.isActive ? [] : definitions.filter((d) => d.category === run.category && d.mode === mode)
  );
  const offeredPresets = $derived(
    presets.filter((p) => offered.some((d) => d.id === p.definitionId))
  );

  function usePreset(id: string) {
    const preset = offeredPresets.find((p) => p.id === id);
    if (!preset) return;
    presetId = id;
    definitionId = preset.definitionId;
    if (preset.defaultStartNotes) startNotes = preset.defaultStartNotes;
  }

  function chooseDefinition(id: string) {
    definitionId = id;
    presetId = undefined;
  }

  async function save() {
    if (!run.id || !definitionId) return;
    const id = run.id;
    const request = {
      definitionId,
      completedAt: run.completedAt,
      startNotes: startNotes || undefined,
      completionNotes: run.isActive ? undefined : completionNotes || undefined,
    };
    await submission.run(async () => {
      await correctInstance({ id, request });
      onClose();
    });
  }
</script>

<Dialog.Root open onOpenChange={(open) => !open && onClose()}>
  <Dialog.Content class="sm:max-w-[425px]" data-testid="tracker-run-edit-dialog">
    <Dialog.Header>
      <Dialog.Title>Edit {run.definitionName}</Dialog.Title>
      <Dialog.Description>Started {formatDayTime(run.startedAt!)}</Dialog.Description>
    </Dialog.Header>
    <div class="grid gap-4 py-4">
      {#if offeredPresets.length > 0}
        <div class="space-y-2">
          <Label for="runPreset">Preset (optional)</Label>
          <Select.Root type="single" bind:value={() => presetId ?? "", usePreset}>
            <Select.Trigger id="runPreset">
              {offeredPresets.find((p) => p.id === presetId)?.name ?? "Select a preset"}
            </Select.Trigger>
            <Select.Content>
              {#each offeredPresets as preset (preset.id)}
                <Select.Item value={preset.id!} label={preset.name} />
              {/each}
            </Select.Content>
          </Select.Root>
          <p class="text-2xs text-muted-foreground">
            A preset fills in the tracker and the start notes.
          </p>
        </div>
      {/if}
      {#if !run.isActive}
        <div class="space-y-2">
          <Label for="runDefinition">Tracker</Label>
          <Select.Root type="single" bind:value={() => definitionId ?? "", chooseDefinition}>
            <Select.Trigger id="runDefinition">
              {offered.find((d) => d.id === definitionId)?.name ?? run.definitionName}
            </Select.Trigger>
            <Select.Content>
              {#each offered as definition (definition.id)}
                <Select.Item value={definition.id!} label={definition.name} />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
      {/if}
      <div class="space-y-2">
        <Label for="runStartNotes">Start notes (optional)</Label>
        <TextareaAutosize id="runStartNotes" bind:value={startNotes} />
      </div>
      {#if !run.isActive}
        <div class="space-y-2">
          <Label for="runCompletionNotes">Completion notes (optional)</Label>
          <TextareaAutosize id="runCompletionNotes" bind:value={completionNotes} />
        </div>
      {/if}
    </div>
    <Dialog.Footer>
      <Button variant="outline" onclick={onClose} disabled={submission.busy}>Cancel</Button>
      <Button onclick={save} disabled={submission.busy}>Save</Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
