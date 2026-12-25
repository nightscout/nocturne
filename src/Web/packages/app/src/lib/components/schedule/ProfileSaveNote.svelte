<script lang="ts">
  import type { Snippet } from "svelte";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";

  /** What the save does to earlier dates and to a profile switch */
  let { children }: { children: Snippet } = $props();
</script>

<Alert.Root variant="warning">
  <TriangleAlert class="h-4 w-4" />
  <Alert.Description>
    Other apps can read this profile. An app that imports its settings from Nocturne can dose with
    these values.
  </Alert.Description>
</Alert.Root>
<p class="text-xs text-muted-foreground">{@render children()}</p>
