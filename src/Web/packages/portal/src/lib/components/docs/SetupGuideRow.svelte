<script lang="ts">
  import { resolve } from "$app/paths";
  import { SETUP_GUIDE_LISTED } from "#lib/data/setup-guide-launch.js";
  import GuideRow from "./GuideRow.svelte";

  let { class: className = "" }: { class?: string } = $props();
</script>

{#if SETUP_GUIDE_LISTED}
  <div class="not-prose border-t border-border {className}">
    <GuideRow
      href={resolve("/docs/setup-guide")}
      title="Your setup guide"
      desc="Answer some questions about your sensor, pump and apps, and get a plan with each step."
      isNew
    />
  </div>
{/if}
