<script lang="ts">
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import ChoiceCard from "./ChoiceCard.svelte";

  let { value = $bindable("fresh"), stillWash }: { value?: string; stillWash?: boolean } =
    $props();
</script>

<RadioGroup.Root bind:value aria-label="Path">
  {#each
    [
      { value: "fresh", title: "Start with a blank slate" },
      { value: "migration", title: "Migrate Nightscout data" },
    ] as option (option.value)
  }
    <ChoiceCard value={option.value} {stillWash}>
      <span class="block">{option.title}</span>
      <span class="block text-sm text-muted-foreground">About {option.value}</span>
    </ChoiceCard>
  {/each}
</RadioGroup.Root>
