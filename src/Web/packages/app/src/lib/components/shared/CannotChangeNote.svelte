<script lang="ts">
  interface Props {
    /**
     * What the viewer's scopes let them see and not change: the page, once at its top, or each such
     * card where they can change another one.
     */
    of: "page" | "card";
  }

  const { of }: Props = $props();
</script>

<p class="text-sm text-muted-foreground" data-testid="cannot-change-note">
  {#if of === "page"}
    You can see this page but not change it.
  {:else}
    You can see this card but not change it.
  {/if}
</p>
