<script lang="ts">
  import type { Computer } from "./computer-of.js";

  interface Props {
    on: Computer;
  }

  let { on }: Props = $props();
</script>

{#if on === "windows"}
  Open the Start menu, type <strong>PowerShell</strong>, and press <strong>Enter</strong>.
{:else if on === "macos"}
  Press <strong>Cmd + Space</strong>, type <strong>Terminal</strong>, and press
  <strong>Return</strong> (Enter).
{:else}
  Open the list of apps, type <strong>Terminal</strong>, and press <strong>Enter</strong>.
{/if}
