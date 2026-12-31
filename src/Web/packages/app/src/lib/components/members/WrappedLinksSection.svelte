<!--
  The site's public links to a year in review, made from the story's share view: copy one, or
  delete it. A deleted or ended link stays in the list for 30 days. Shows only when there are
  links, to a person who may manage sharing; a session someone else started is asked to sign in
  again. The demo's visitor holds the permission but the API refuses it, so it sees nothing.
-->
<script lang="ts">
  import { WrappedLinkKind, type WrappedLinkDto } from "@nocturne/api-client";
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import Sparkles from "@lucide/svelte/icons/sparkles";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { page } from "$app/state";
  import { deleteLink, getLinks } from "#lib/api/generated/wrappedLinks.generated.remote.js";
<<<<<<< origin/main
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
=======
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
>>>>>>> refs/pr/8106
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { ReadFailed } from "#lib/components/shared/index.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { slideLabel } from "#lib/components/wrapped/slides/names.svelte.js";
  import { parseIsoDate } from "#lib/components/wrapped/slides/story-format.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";

  let {
    /** The session started from a sign-in link; the links are the person's own sign-in's to manage. */
    signInRequired = false,
  }: { signInRequired?: boolean } = $props();

  const canManage = $derived(
    page.data.refusedAsDemoSubject !== true &&
      satisfiesScope(page.data.effectivePermissions ?? [], "sharing.manage")
  );
  const linksQuery = $derived(canManage && !signInRequired ? getLinks() : null);
  const links = $derived(linksQuery?.current?.links ?? []);
  const failed = $derived(linksQuery?.current == null && !!linksQuery?.error);

  const copied = createCopyFeedback();
  let deleting = $state<string | null>(null);
  let deleteError = $state<string | null>(null);

  function title(link: WrappedLinkDto): string {
    if (link.kind === WrappedLinkKind.Story) return `Your ${link.year} in review`;
    return `${slideLabel(link.slideKind) || "One slide"}, ${link.year}`;
  }

  async function remove(link: WrappedLinkDto) {
    if (!link.id) return;
    deleting = link.id;
    deleteError = null;
    try {
      await deleteLink(link.id).updates(getLinks);
    } catch (err) {
      if (errorStatus(err) === 404) {
        await linksQuery?.refresh();
      } else {
        deleteError = describeSubmitError(err, "Could not delete the link. Try again.");
      }
    } finally {
      deleting = null;
    }
  }
</script>

{#if canManage && signInRequired}
  <section class="space-y-4" aria-labelledby="wrapped-links-heading" data-testid="wrapped-links">
    <h2 id="wrapped-links-heading" class="flex items-center gap-2 text-lg font-semibold">
      <Sparkles class="h-5 w-5" aria-hidden="true" />
      Year in review links
    </h2>
    <SignInGate reason="Sign in again to see the year in review links." />
  </section>
{:else if links.length > 0 || failed}
  <section class="space-y-4" aria-labelledby="wrapped-links-heading" data-testid="wrapped-links">
    <div>
      <h2 id="wrapped-links-heading" class="flex items-center gap-2 text-lg font-semibold">
        <Sparkles class="h-5 w-5" aria-hidden="true" />
        Year in review links
      </h2>
      <p class="mt-0.5 text-sm text-muted-foreground">
        Anyone with one of these links can see what it shows.
      </p>
    </div>

    {#if failed}
      <ReadFailed compact message="Could not load the year in review links." query={linksQuery} />
    {/if}
    {#if deleteError}
      <p class="text-sm text-destructive" role="alert">{deleteError}</p>
    {/if}

    <ul class="space-y-2">
      {#each links as link (link.id)}
        <li class={link.revokedAt ? "opacity-60" : undefined}>
          <Card.Root>
            <Card.Content class="flex flex-wrap items-center gap-3 py-3">
              <div class="min-w-0 flex-1">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="truncate text-sm font-medium">{title(link)}</span>
                  <Badge variant="outline">
                    {link.kind === WrappedLinkKind.Story ? "Full story" : "Image"}
                  </Badge>
                  {#if link.expired}
                    <Badge variant="secondary">Ended</Badge>
                  {:else if link.revokedAt}
                    <Badge variant="secondary">Deleted</Badge>
                  {/if}
                </div>
                <div class="mt-1 flex flex-wrap gap-x-3 gap-y-0.5 text-xs text-muted-foreground">
                  {#if link.createdAt}
                    <span>
                      {#if link.createdByName}
                        Made on {formatMediumDate(link.createdAt)} by {link.createdByName}
                      {:else}
                        Made on {formatMediumDate(link.createdAt)}
                      {/if}
                    </span>
                  {/if}
                  {#if link.expired}
                    {#if link.endsOn}
                      <span>Ended on {formatMediumDate(parseIsoDate(link.endsOn))}</span>
                    {/if}
                  {:else if link.revokedAt}
                    <span>Deleted on {formatMediumDate(link.revokedAt)}</span>
                  {:else if link.endsOn}
                    <span>Stops working on {formatMediumDate(parseIsoDate(link.endsOn))}</span>
                  {/if}
                </div>
              </div>
              {#if link.url && !link.revokedAt}
                <Button
                  variant="outline"
                  size="sm"
                  onclick={() => link.url && copied.copy(link.url, link.id)}
                >
                  {#if copied.isCopied(link.id)}
                    <Check class="h-3.5 w-3.5 text-success" aria-hidden="true" />
                  {:else}
                    <Copy class="h-3.5 w-3.5" aria-hidden="true" />
                  {/if}
                  Copy link
                </Button>
              {/if}
              {#if !link.revokedAt}
                <ConfirmDialog
                  title="Delete link"
                  confirmLabel="Delete link"
                  destructive
                  busy={deleting === link.id}
                  onConfirm={() => remove(link)}
                >
                  {#snippet trigger(props)}
                    <Button
                      {...props}
                      variant="ghost-destructive"
                      size="sm"
                      disabled={deleting === link.id}
                    >
                      <Trash2 class="h-3.5 w-3.5" aria-hidden="true" />
                      Delete link
                    </Button>
                  {/snippet}
                  {#snippet description()}
                    Delete this link? The link stops working within 10 minutes. Sites where people
                    posted the link can keep showing their copy of the image.
                  {/snippet}
                </ConfirmDialog>
              {/if}
            </Card.Content>
          </Card.Root>
        </li>
      {/each}
    </ul>
  </section>
{/if}
