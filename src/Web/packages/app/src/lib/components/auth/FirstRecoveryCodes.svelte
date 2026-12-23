<script lang="ts">
  import type { ComponentProps } from "svelte";
  import RecoveryCodes from "./RecoveryCodes.svelte";

  let props: ComponentProps<typeof RecoveryCodes> = $props();
</script>

<div class="space-y-3" data-testid="first-recovery-codes">
  <p class="text-sm text-muted-foreground">
    You are signed in. Your account had no recovery codes, so we made them now.
  </p>
  <RecoveryCodes {...props} />
</div>
