<script lang="ts">
  import type { ComponentProps } from "svelte";
  import RecoveryCodes from "./RecoveryCodes.svelte";

  let rest: ComponentProps<typeof RecoveryCodes> = $props();
</script>

<div class="space-y-3" data-testid="first-recovery-codes">
  <p class="text-sm text-muted-foreground">
    Your account had no recovery codes, so we made them now.
  </p>
  <RecoveryCodes {...rest} />
</div>
