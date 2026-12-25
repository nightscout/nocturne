<script lang="ts">
  import Play from "@lucide/svelte/icons/play";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { CompletionReason, TrackerInstanceDto, TrackerPresetDto } from "#lib/api/index.js";
  import ReplacedReasonField from "./ReplacedReasonField.svelte";

  interface Props {
    preset: TrackerPresetDto;
    run: TrackerInstanceDto;
    inferred: CompletionReason;
    /** Called with the reason the person chose, undefined when they left the inferred one. */
    onApply: (chosen: CompletionReason | undefined) => void;
    onClose: () => void;
  }

  let { preset, run, inferred, onApply, onClose }: Props = $props();

  let chosen = $state<CompletionReason>();
</script>

<Dialog.Root open onOpenChange={(open) => !open && onClose()}>
  <Dialog.Content class="sm:max-w-[425px]" data-testid="preset-apply-dialog">
    <Dialog.Header>
      <Dialog.Title>Apply {preset.name}</Dialog.Title>
      <Dialog.Description>Select why the running tracker ended.</Dialog.Description>
    </Dialog.Header>
    <div class="py-4">
      <ReplacedReasonField {run} {inferred} bind:chosen />
    </div>
    <Dialog.Footer>
      <Button variant="outline" onclick={onClose}>Cancel</Button>
      <Button onclick={() => onApply(chosen)}>
        <Play class="h-4 w-4 mr-2" />
        Apply
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
