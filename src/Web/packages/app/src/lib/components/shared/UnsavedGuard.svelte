<!--
  Asks before the page leaves unsaved changes. A navigation in the app waits for the
  member's answer in a dialog. A reload, a closed tab or another site gets the browser's own question:
  SvelteKit cancels its "leave" navigation from the page's beforeunload event.
-->
<script lang="ts">
  import { beforeNavigate, goto } from "$app/navigation";
  import { hardNavigate } from "#lib/navigation/hard-navigate.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";

  interface Props {
    /** Whether the page has changes that are not saved. */
    dirty: boolean;
    /**
     * Whether this browser keeps those changes (see `ReportDraft.kept`); absent where nothing keeps
     * them.
     */
    kept?: boolean;
    /** Whether the page has one member to keep changes for (see `ReportDraft.keeps`). */
    keeps?: boolean;
  }

  let { dirty, kept, keeps = true }: Props = $props();

  /** Where the cancelled navigation went, while the dialog asks. */
  let pending = $state<{ url: URL; unloads: boolean } | null>(null);
  /** Set while the navigation the member confirmed runs, so it is not asked about again. */
  let leaving = false;

  beforeNavigate((navigation) => {
    if (!dirty || leaving) return;
    // A shallow change keeps the page. Going back is shallow by how its target entry was made, and leaves.
    if (navigation.shallow && navigation.type !== "popstate") return;
    if (navigation.type === "leave") {
      navigation.cancel();
      return;
    }
    const to = navigation.to?.url;
    if (!to) return;
    navigation.cancel();
    pending = {
      url: to,
      unloads: navigation.willUnload || to.origin !== window.location.origin,
    };
  });

  async function leave() {
    const to = pending;
    pending = null;
    if (!to) return;
    leaving = true;
    if (to.unloads) {
      // `leaving` stays set: the page's beforeunload event can come after this returns.
      hardNavigate(to.url.href);
      return;
    }
    try {
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- the URL of a navigation SvelteKit already resolved
      await goto(to.url);
    } finally {
      leaving = false;
    }
  }
</script>

<ConfirmDialog
  open={pending !== null}
  onOpenChange={(open) => {
    if (!open) pending = null;
  }}
  title="Leave without saving?"
  confirmLabel="Leave"
  cancelLabel="Stay"
  destructive
  onConfirm={leave}
>
  {#snippet description()}
    {#if kept === undefined}
      Your changes are not saved. You lose them when you leave.
    {:else if !keeps}
      Your changes are not saved. Nocturne keeps unsaved changes in the browser only for a signed-in
      member, so you lose them when you leave.
    {:else if kept}
      Your changes are not saved. This browser keeps them, and the report opens with them when you
      come back.
    {:else}
      Your changes are not saved. This browser could not keep them, so you lose them when you leave.
    {/if}
  {/snippet}
</ConfirmDialog>
