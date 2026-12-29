<script lang="ts">
  import { resolve } from "$app/paths";
  import { Badge } from "@nocturne/ui/ui/badge";
  import { SETUP_GUIDE_LISTED } from "#lib/data/setup-guide-launch.js";

  let { class: className = "" }: { class?: string } = $props();
</script>

{#if SETUP_GUIDE_LISTED}
  <a
    href={resolve("/docs/setup-guide")}
    class="inline-flex items-center gap-2 py-1.5 text-sm font-semibold text-foreground no-underline hover:text-primary {className}"
  >
    Your setup guide
    <Badge variant="secondary">New</Badge>
  </a>
{/if}
