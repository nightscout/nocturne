<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import FirstRecoveryCodes from "./FirstRecoveryCodes.svelte";
  import { lateSignIn } from "./late-sign-in.svelte";

  /** Codes cannot be shown again, so they hold the dialog open until saved. */
  const showingCodes = $derived(lateSignIn.recoveryCodes.length > 0);
</script>

<!-- Only a close reaches onOpenChange: nothing inside opens the dialog, and codes cannot close it. -->
<Dialog.Root open={lateSignIn.waiting} onOpenChange={() => lateSignIn.dismissRecoveryEnrolment()}>
  <Dialog.Content
    class="sm:max-w-md"
    showClose={!showingCodes}
    escapeKeydownBehavior={showingCodes ? "ignore" : "close"}
    interactOutsideBehavior={showingCodes ? "ignore" : "close"}
  >
    {#if showingCodes}
      <Dialog.Header>
        <Dialog.Title>Your new recovery codes</Dialog.Title>
        <Dialog.Description>
          Your sign-in completed after the sign-in form closed.
        </Dialog.Description>
      </Dialog.Header>

      <!-- The next set starts with its own save gate closed. -->
      {#key lateSignIn.recoveryCodes}
        <FirstRecoveryCodes
          codes={[...lateSignIn.recoveryCodes]}
          onContinue={() => lateSignIn.dismiss()}
          survivesNavigation
        />
      {/key}
    {:else if lateSignIn.recoveryEnrolment}
      <Dialog.Header>
        <Dialog.Title>Finish your account recovery</Dialog.Title>
        <Dialog.Description>
          The server accepted your recovery code after the sign-in form closed. You cannot use that
          code again.
        </Dialog.Description>
      </Dialog.Header>

      <Button
        href={lateSignIn.recoveryEnrolment}
        class="w-full"
        onclick={() => lateSignIn.dismissRecoveryEnrolment()}
      >
        Create a passkey
      </Button>
    {/if}
  </Dialog.Content>
</Dialog.Root>
