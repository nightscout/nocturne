<script lang="ts">
  interface Props {
    /** What the reader sees and cannot change. */
    of: "page" | "card";
  }

  const { of }: Props = $props();
</script>

<p class="text-sm text-muted-foreground" data-testid="read-only-note">
  {#if of === "page"}
    You can see this page but not change it.
  {:else}
    You can see this card but not change it.
  {/if}
</p>
