<script lang="ts">
  import type { NotificationActions } from "./notification-actions.svelte.js";

  let { actions }: { actions: NotificationActions } = $props();
</script>

{#if actions.mealMatchReviewDialog.component}
  <actions.mealMatchReviewDialog.component
    bind:open={actions.mealMatchReviewDialog.open}
    onOpenChange={(value: boolean) => {
      actions.mealMatchReviewDialog.open = value;
      if (!value) actions.reviewNotification = null;
    }}
    notification={actions.reviewNotification}
    onComplete={actions.handleReviewComplete}
  />
{/if}

{#if actions.releaseNotesDialog.component}
  <actions.releaseNotesDialog.component
    bind:open={actions.releaseNotesDialog.open}
    notification={actions.releaseNotification}
  />
{/if}
