<script lang="ts">
  import type { Snippet } from "svelte";
  import { getInstallGuide } from "./guide.svelte.js";

  interface Props {
    /** Where a person reads the section. */
    on: "page" | "setup-guide";
    children: Snippet;
  }

  let { on, children }: Props = $props();

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

{#if (on === "setup-guide") === (guide?.inSetupGuide === true)}{@render children()}{/if}
