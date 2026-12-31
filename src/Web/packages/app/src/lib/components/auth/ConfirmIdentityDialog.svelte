<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import LoginForm from "./LoginForm.svelte";
  import { confirmIdentity } from "./confirm-identity.svelte";

  const returnUrl = $derived.by(() => {
    const { pathname, search } = shownAddress();
    return pathname + search;
  });
  let signingIn = $state(false);
</script>

<Dialog.Root
  open={confirmIdentity.open}
  onOpenChange={(open) => {
    if (!open) confirmIdentity.settle(false);
  }}
>
  <Dialog.Content
    class="sm:max-w-md"
    showClose={!signingIn}
    escapeKeydownBehavior={signingIn ? "ignore" : "close"}
    interactOutsideBehavior={signingIn ? "ignore" : "close"}
  >
    <Dialog.Header>
      <Dialog.Title>Confirm it is you</Dialog.Title>
      <Dialog.Description>
        This session started from a sign-in link. Sign in again, then do the action again.
      </Dialog.Description>
    </Dialog.Header>

    {#if confirmIdentity.open}
      <LoginForm
        {returnUrl}
        onSuccess={() => confirmIdentity.settle(true)}
        onBusyChange={(busy) => (signingIn = busy)}
        onLeave={() => confirmIdentity.settle(false)}
      />
    {/if}
  </Dialog.Content>
</Dialog.Root>
