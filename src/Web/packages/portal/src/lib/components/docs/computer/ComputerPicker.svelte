<script lang="ts">
  import ChoicePicker from "../choice/ChoicePicker.svelte";
  import { COMPUTERS } from "./computer-of.js";
  import { computer, computerName } from "./computer.svelte.js";

  const OPTIONS = COMPUTERS.map((value) => ({ value, title: computerName(value) }));
</script>

<ChoicePicker
  choice={computer}
  label="Which computer do you use to install the app?"
  options={OPTIONS}
  class="sm:grid-cols-3"
>
  {#snippet resting()}
    <p class="text-sm text-muted-foreground">
      This page has the steps for Windows, Mac and Linux. Use the ones with the name of your system.
    </p>
  {/snippet}
  {#snippet hint()}
    {#if computer.current}
      The page shows only the steps for {computerName(computer.current)}.
    {:else}
      Select one, and the page shows only the steps for it.
    {/if}
  {/snippet}
</ChoicePicker>
