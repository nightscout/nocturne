<script lang="ts">
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import ChoiceCard from "./ChoiceCard.svelte";

  let { value = $bindable("fresh") }: { value?: string } = $props();
</script>

<RadioGroup.Root bind:value aria-label="Path">
  <ChoiceCard value="fresh"><span data-drop-obstacle>Start with a blank slate</span></ChoiceCard>
  <ChoiceCard value="migration"><span data-drop-obstacle>Migrate Nightscout data</span></ChoiceCard>
</RadioGroup.Root>
