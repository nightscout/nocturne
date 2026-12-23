<script lang="ts">
  import { ReadFailed } from "#lib/components/shared/index.js";
  import { isRefusal } from "#lib/forms/submit-error.js";

  interface Props {
    error: unknown;
    /**
     * What to say when the read failed. A refusal is not a failure, and a reload does not change
     * it.
     */
    message: string;
  }

  const { error, message }: Props = $props();
</script>

{#if isRefusal(error)}
  <p class="py-4 text-center text-xs text-muted-foreground">Not available with your access</p>
{:else}
  <ReadFailed compact {message} />
{/if}
