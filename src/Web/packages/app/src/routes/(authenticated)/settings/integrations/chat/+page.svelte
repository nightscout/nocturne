<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Link2Off from "@lucide/svelte/icons/link-2-off";
  import Star from "@lucide/svelte/icons/star";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Save from "@lucide/svelte/icons/save";
  import X from "@lucide/svelte/icons/x";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import AppLogo from "#lib/components/ui/AppLogo.svelte";
  import { platformName } from "@nocturne/bot/platform-names";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import {
    getLinks,
    setDefault,
    updateLink,
    revokeLink,
  } from "#lib/api/generated/chatIdentities.generated.remote.js";
  import { getDiscordConfig } from "./discord.remote";
  import DiscordSection from "./DiscordSection.svelte";
  import FormError from "#lib/forms/FormError.svelte";
  import { describeSubmitError } from "#lib/forms/submit-error.js";

  // Queries
  const linksQuery = getLinks();
  const links = $derived(linksQuery.current ?? []);
  const configQuery = getDiscordConfig();
  const config = $derived(configQuery.current);

  let editingId: string | null = $state(null);
  let editLabel = $state("");
  let editDisplayName = $state("");

  /** Why the edit cannot be saved: a link always has a label and a display name. */
  const editIssues = $derived([
    ...(editLabel.trim() ? [] : ["Enter a label."]),
    ...(editDisplayName.trim() ? [] : ["Enter a display name."]),
  ]);

  // Action states
  let actionError = $state<string | null>(null);
  let isSettingDefault = $state<string | null>(null);
  let isSavingEdit = $state(false);
  let isRevoking = $state<string | null>(null);

  function startEdit(id: string, label: string, displayName: string) {
    editingId = id;
    editLabel = label;
    editDisplayName = displayName;
  }

  function cancelEdit() {
    editingId = null;
    editLabel = "";
    editDisplayName = "";
  }

  async function handleSetDefault(id: string) {
    isSettingDefault = id;
    actionError = null;
    try {
      await setDefault(id);
    } catch (err) {
      actionError = describeSubmitError(err, "Failed to set default link.");
    } finally {
      isSettingDefault = null;
    }
  }

  async function handleUpdateLink(id: string) {
    if (editIssues.length > 0) return;
    isSavingEdit = true;
    actionError = null;
    try {
      await updateLink({
        id,
        request: { label: editLabel.trim(), displayName: editDisplayName.trim() },
      });
      cancelEdit();
    } catch (err) {
      actionError = describeSubmitError(err, "Failed to update link.");
    } finally {
      isSavingEdit = false;
    }
  }

  async function handleRevokeLink(id: string) {
    isRevoking = id;
    actionError = null;
    try {
      await revokeLink(id);
    } catch (err) {
      actionError = describeSubmitError(err, "Failed to revoke link.");
    } finally {
      isRevoking = null;
    }
  }
</script>

<div class="@container container mx-auto max-w-2xl p-3 @md:p-6 space-y-6">
  <div>
    <h1 class="text-2xl font-bold">Chat accounts</h1>
    <p class="text-muted-foreground">
      Link a chat account to query glucose and receive alerts through the Nocturne bot.
    </p>
  </div>

  {#if actionError}
    <Card.Root variant="destructive">
      <Card.Content class="pt-6">
        <p class="text-sm text-destructive" role="alert">{actionError}</p>
      </Card.Content>
    </Card.Root>
  {/if}

  <Card.Root>
    <Card.Header>
      <Card.Title>Linked accounts</Card.Title>
      <Card.Description>
        <!-- prettier-ignore -->
        Chat accounts linked to <strong>this Nocturne account</strong>. In the chat app, run
        <code>/bg label</code> with the label of an account to see its glucose. Without a label,
        <code>/bg</code> uses the default account.
      </Card.Description>
    </Card.Header>
    <Card.Content class="space-y-3">
      {#if linksQuery.current === undefined && linksQuery.error}
        <ReadFailed
          compact
          message="Could not load the chat accounts. Reload the page to try again."
        />
      {:else if linksQuery.current === undefined}
        <ReadPending />
      {:else if links.length === 0}
        <EmptyState
          art="chat-bubble"
          title="No chat accounts linked yet"
          body="To link Discord, use the Discord section below. In another chat app, send /connect to the Nocturne bot."
        />
      {:else}
        {#each links as link (link.id)}
          <div class="flex flex-col gap-2 p-3 border rounded-md" data-testid="chat-account">
            {#if editingId === link.id}
              <div class="space-y-2">
                <div class="space-y-1">
                  <Label for="label-{link.id}">Label (used in <code>/bg label</code>)</Label>
                  <Input
                    id="label-{link.id}"
                    bind:value={editLabel}
                    pattern="[a-z0-9][a-z0-9\-]{'{ 0,62}'}[a-z0-9]?"
                    placeholder="For example, lily"
                    required
                  />
                </div>
                <div class="space-y-1">
                  <Label for="displayName-{link.id}">Display name</Label>
                  <Input
                    id="displayName-{link.id}"
                    bind:value={editDisplayName}
                    placeholder="For example, Lily"
                    required
                  />
                </div>
                <FormError issues={editIssues} />
                <div class="flex gap-2">
                  <Button
                    size="sm"
                    disabled={isSavingEdit || editIssues.length > 0}
                    onclick={() => handleUpdateLink(link.id ?? "")}
                  >
                    {#if isSavingEdit}
                      <Loader2 class="size-4 mr-1 animate-spin" />
                    {:else}
                      <Save class="size-4 mr-1" />
                    {/if}
                    Save
                  </Button>
                  <Button type="button" variant="ghost" size="sm" onclick={cancelEdit}>
                    <X class="size-4 mr-1" />
                    Cancel
                  </Button>
                </div>
              </div>
            {:else}
              <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
                <div class="flex min-w-0 grow basis-48 items-center gap-2">
                  <div class="size-8 shrink-0 overflow-hidden rounded-md bg-muted">
                    <AppLogo icon={link.platform} />
                  </div>
                  <div class="min-w-0">
                    <div class="font-medium flex items-center gap-2">
                      <span class="truncate">{link.displayName}</span>
                      {#if link.isDefault}
                        <Badge variant="secondary" class="shrink-0">Default</Badge>
                      {/if}
                    </div>
                    <div class="text-xs text-muted-foreground truncate">
                      <code>{link.label}</code>
                      · {platformName(link.platform ?? "")}
                      {#if link.platformUserId}
                        <code>{link.platformUserId}</code>
                      {/if}
                    </div>
                    {#if
                      link.isOwnedByCaller &&
                      link.platform === "discord" &&
                      link.platformUserId &&
                      config?.relay?.unheldUserIds.includes(link.platformUserId)
                    }
                      <div class="text-xs text-destructive">
                        Nocturne Relay has no link for this Discord account, so it sends no alerts
                        to it.
                        {#if config.relay.connectCode}
                          To link it again, run <code>/connect {config.relay.connectCode}</code> in
                          Discord.
                        {/if}
                      </div>
                    {/if}
                    {#if !link.isDefault && link.defaultLabel}
                      <div class="text-xs text-muted-foreground truncate">
                        <code>/bg</code> without a label goes to <code>{link.defaultLabel}</code> on
                        another Nocturne account.
                      </div>
                    {/if}
                  </div>
                </div>
                {#if link.isOwnedByCaller}
                  <div class="ml-auto flex shrink-0 gap-1">
                    {#if !link.isDefault}
                      <Button
                        size="icon"
                        variant="ghost"
                        title="Set as default"
                        disabled={isSettingDefault === link.id}
                        onclick={() => handleSetDefault(link.id ?? "")}
                      >
                        {#if isSettingDefault === link.id}
                          <Loader2 class="size-4 animate-spin" />
                        {:else}
                          <Star class="size-4" />
                        {/if}
                      </Button>
                    {/if}
                    <Button
                      type="button"
                      size="icon"
                      variant="ghost"
                      title="Edit"
                      onclick={() =>
                        startEdit(link.id ?? "", link.label ?? "", link.displayName ?? "")
                      }
                    >
                      <Pencil class="size-4" />
                    </Button>
                    <Button
                      type="button"
                      size="icon"
                      variant="ghost"
                      title="Revoke"
                      disabled={isRevoking === link.id}
                      onclick={() => handleRevokeLink(link.id ?? "")}
                    >
                      {#if isRevoking === link.id}
                        <Loader2 class="size-4 animate-spin" />
                      {:else}
                        <Link2Off class="size-4" />
                      {/if}
                    </Button>
                  </div>
                {/if}
              </div>
            {/if}
          </div>
        {/each}
      {/if}
    </Card.Content>
  </Card.Root>

  <DiscordSection {config} />
</div>
