<!--
  The face being edited, full screen as a screen shows it, changes not yet saved included. It reads
  the glucose and face data sources the editor provides.
-->
<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import ClockScreen from "#lib/components/clock/ClockScreen.svelte";
  import type { ClockFaceConfig } from "#lib/api/index.js";

  interface Props {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    config: ClockFaceConfig;
  }

  let { open, onOpenChange, config }: Props = $props();
</script>

<Dialog.Root {open} {onOpenChange}>
  <Dialog.Content fullscreen class="dark">
    <Dialog.Title class="sr-only">Preview</Dialog.Title>
    <ClockScreen {config} />
  </Dialog.Content>
</Dialog.Root>
