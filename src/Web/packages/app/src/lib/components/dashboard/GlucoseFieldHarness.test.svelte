<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import GlucoseField from "./GlucoseField.svelte";
  import type { GlucoseFieldText } from "#lib/utils/glucose-field-text.svelte.js";

  interface Props {
    text: GlucoseFieldText;
    width: number;
    announcement?: string;
  }

  const { text, width, announcement = "" }: Props = $props();
</script>

<div class="w-(--field-width)" style:--field-width="{width}px">
  <GlucoseField {text} {announcement}>
    {#snippet leading()}
      <Button variant="ghost" size="icon" aria-label="Menu" />
    {/snippet}
  </GlucoseField>
</div>
