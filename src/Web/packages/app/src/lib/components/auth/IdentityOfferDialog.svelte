<script lang="ts">
  import { invalidate } from "$app/navigation";
  import { toast } from "svelte-sonner";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import * as AlertDialog from "#lib/components/ui/alert-dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { PendingIdentityLinkDto } from "#lib/api/index.js";
  import { add, decline } from "#lib/api/generated/pendingIdentityLinks.generated.remote.js";
  import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "./confirm-identity.svelte.js";

  interface Props {
    /** The identity this browser was offered; asked about only when it carries the question. */
    offer: PendingIdentityLinkDto | null | undefined;
  }

  const { offer }: Props = $props();

  let busy = $state<"add" | "decline" | null>(null);
  // The answered offer stays in the page data until the next load.
  let answeredId = $state<string | null>(null);

  const provider = $derived(offer?.providerName ?? "");
  const question = $derived(offer?.question);
  const open = $derived(Boolean(question?.offerId) && question?.offerId !== answeredId);

  async function answer(choice: "add" | "decline") {
    const offerId = question?.offerId;
    if (!offerId || busy) return;
    const providerName = provider;
    busy = choice;
    try {
      await (choice === "add" ? add : decline)({ offerId });
      if (choice === "add") toast.success(`You can now sign in with ${providerName}.`);
    } catch (err: unknown) {
      report(err, choice, providerName);
    } finally {
      // Closed after a failure too, so a server that does not answer cannot hold the page. An offer
      // that is still open is asked about again on the next load.
      answeredId = offerId;
      busy = null;
    }
    void invalidate(SHELL_DATA_KEY);
  }

  function report(err: unknown, choice: "add" | "decline", providerName: string) {
    if (confirmIdentity.askAfterRefusal(err)) return;
    const status = errorStatus(err);
    if (status === 404) {
      if (choice === "add") {
        toast.error(`The time to add this account ended. Sign in with ${providerName} again.`);
      }
      return;
    }
    if (status === 409) {
      toast.error(`A different Nocturne account already uses this ${providerName} account.`);
      return;
    }
    toast.error(
      describeSubmitError(
        err,
        choice === "add"
          ? `Nocturne did not add the ${providerName} account.`
          : "Nocturne did not save your answer."
      )
    );
  }
</script>

<AlertDialog.Root {open}>
  <AlertDialog.Content escapeKeydownBehavior="ignore" data-testid="identity-offer">
    <AlertDialog.Header>
      <AlertDialog.Title>
        {#if question?.loginName}
          Add {provider} account {question.loginName} to your account?
        {:else}
          Add this {provider} account to your account?
        {/if}
      </AlertDialog.Title>
      <AlertDialog.Description>
        The email of this {provider} account is {question?.email}. Add it only if it is your {provider}
        account. A person who can sign in to it can then open your Nocturne account.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <Button variant="outline" disabled={busy !== null} onclick={() => answer("decline")}>
        {#if busy === "decline"}<Loader2 class="h-4 w-4 animate-spin" />{/if}
        Do not add
      </Button>
      <Button disabled={busy !== null} onclick={() => answer("add")}>
        {#if busy === "add"}<Loader2 class="h-4 w-4 animate-spin" />{/if}
        Add
      </Button>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
