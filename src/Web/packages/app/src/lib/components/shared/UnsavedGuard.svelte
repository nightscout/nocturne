<!--
  Asks before the page leaves unsaved changes, or something else that `message` names. A navigation
  in the app waits for the member's answer in a dialog. A reload, a closed tab or another site gets
  the browser's own question: SvelteKit cancels its "leave" navigation from the page's beforeunload
  event.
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
    title?: string;
    /** Says what is lost, in place of the sentences about unsaved changes. */
    message?: string;
    /**
     * Whether what is unsaved stays on screen over a navigation in the app, so that only leaving
     * the document loses it.
     */
    survivesNavigation?: boolean;
    /** The member chose to leave. Runs before the navigation. */
    onLeave?: () => void;
  }

  let {
    dirty,
    kept,
    keeps = true,
    title = "Leave without saving?",
    message,
    survivesNavigation = false,
    onLeave,
  }: Props = $props();

  /** Where the cancelled navigation went, while the dialog asks. */
  let pending = $state<{ url: URL; unloads: boolean; delta?: number } | null>(null);
  /** Set while the navigation the member confirmed runs, so it is not asked about again. */
  let leaving = false;

  beforeNavigate((navigation) => {
    if (leaving && navigation.type === "popstate") {
      navigation.complete.then(stopLeaving, stopLeaving);
    }
    if (!dirty || leaving) return;
    // A shallow change keeps the page. Going back is shallow by how its target entry was made, and leaves.
    if (navigation.shallow && navigation.type !== "popstate") return;
    if (survivesNavigation && !navigation.willUnload) return;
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
      delta: navigation.type === "popstate" ? navigation.delta : undefined,
    };
  });

  function stopLeaving() {
    leaving = false;
  }

  async function leave() {
    const to = pending;
    pending = null;
    if (!to) return;
    leaving = true;
    onLeave?.();
    if (to.delta !== undefined) {
      // Only a traversal opens the entry itself: `goto` adds another one, without its state and
      // scroll position. It runs later, so the guard clears `leaving` when it has passed.
      history.go(to.delta);
      return;
    }
    if (to.unloads) {
      // `leaving` stays set: the page's beforeunload event can come after this returns.
      hardNavigate(to.url.href);
      return;
    }
    try {
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- the URL of a navigation SvelteKit already resolved
      await goto(to.url);
    } finally {
      stopLeaving();
    }
  }
</script>

<ConfirmDialog
  open={pending !== null}
  onOpenChange={(open) => {
    if (!open) pending = null;
  }}
  {title}
  confirmLabel="Leave"
  cancelLabel="Stay"
  destructive
  onConfirm={leave}
>
  {#snippet description()}
    {#if message}
      {message}
    {:else if kept === undefined}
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
