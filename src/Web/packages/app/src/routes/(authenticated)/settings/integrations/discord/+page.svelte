<script lang="ts">
  import { instanceNotFound } from "#lib/api/sign-in-messages.svelte.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Link2 from "@lucide/svelte/icons/link-2";
  import Link2Off from "@lucide/svelte/icons/link-2-off";
  import Plus from "@lucide/svelte/icons/plus";
  import Star from "@lucide/svelte/icons/star";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Save from "@lucide/svelte/icons/save";
  import X from "@lucide/svelte/icons/x";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    getLinks,
    setDefault,
    updateLink,
    revokeLink,
  } from "#lib/api/generated/chatIdentities.generated.remote.js";
  import {
    getDiscordConfig,
    initiateDiscordLink,
    initiateRelayDiscord,
    type RelayDiscordRefusal,
  } from "./discord.remote";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

  // Queries
  const linksQuery = getLinks();
  const links = $derived(linksQuery.current ?? []);
  const configQuery = getDiscordConfig();
  const config = $derived(configQuery.current);

  let editingId: string | null = $state(null);
  let editLabel = $state("");
  let editDisplayName = $state("");

  // Action states
  let isLinking = $state(false);
  let isAddingBot = $state(false);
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
    isSavingEdit = true;
    actionError = null;
    try {
      await updateLink({
        id,
        request: {
          label: editLabel || undefined,
          displayName: editDisplayName || undefined,
        },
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

  async function handleLinkDiscord() {
    isLinking = true;
    actionError = null;
    try {
      const result = await initiateDiscordLink(undefined);
      if (result && "error" in result) {
        actionError = result.error ?? null;
      } else if (result && "redirectUrl" in result) {
        window.location.href = result.redirectUrl;
        return;
      }
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      actionError = describeSubmitError(err, "Failed to start Discord link flow.");
    } finally {
      isLinking = false;
    }
  }

  function relayRefusal(refusal: RelayDiscordRefusal): string {
    switch (refusal) {
      case "not_offered":
        return "Nocturne Relay does not offer Discord to this server.";
      case "plan_ended":
        return "The Nocturne Relay plan of this server has ended. You cannot link a new Discord account.";
      case "link_limit_reached":
        return "This server has the maximum number of people with a Discord link through Nocturne Relay.";
      case "server_limit_reached":
        return "This server has the maximum number of Discord servers for Nocturne Relay.";
      case "forbidden":
        return "Only a platform admin can add the bot to a Discord server.";
      case "busy":
        return "Nocturne Relay is busy. Try again in a minute.";
      case "no_tenant":
        return instanceNotFound();
      case "unreachable":
        return "Nocturne Relay could not be reached. Try again later.";
    }
  }

  async function handleRelayDiscord(purpose: "link" | "install") {
    if (purpose === "link") isLinking = true;
    else isAddingBot = true;
    actionError = null;
    try {
      const result = await initiateRelayDiscord(purpose);
      if ("refused" in result) {
        actionError = relayRefusal(result.refused);
      } else {
        window.location.href = result.redirectUrl;
        return;
      }
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      actionError = describeSubmitError(err, "Failed to start Discord link flow.");
    } finally {
      isLinking = false;
      isAddingBot = false;
    }
  }

  const botInviteUrl = $derived(
    config?.discordApplicationId
      ? `https://discord.com/api/oauth2/authorize?client_id=${config.discordApplicationId}&scope=bot+applications.commands&permissions=2147484672`
      : null
  );
</script>

<div class="@container container mx-auto max-w-2xl p-3 @md:p-6 space-y-6">
  <div>
    <h1 class="text-2xl font-bold">Discord integration</h1>
    <p class="text-muted-foreground">
      Link your Discord account to query glucose and receive alerts through the Nocturne bot.
    </p>
  </div>

  {#if actionError}
    <Card.Root variant="destructive">
      <Card.Content class="pt-6">
        <p class="text-sm text-destructive">{actionError}</p>
      </Card.Content>
    </Card.Root>
  {/if}

  <Card.Root>
    <Card.Header>
      <Card.Title>Linked accounts</Card.Title>
      <Card.Description>
        Discord accounts linked to
        <strong>this Nocturne account</strong>
        . Each one can be queried from Discord with
        <code>/bg <label></label></code>
        .
      </Card.Description>
    </Card.Header>
    <Card.Content class="space-y-3">
      {#if links.length === 0}
        <EmptyState
          art="chat-bubble"
          title="No Discord accounts linked yet"
          body="Use the button below to connect one."
        />
      {:else}
        {#each links as link (link.id)}
          <div class="flex flex-col gap-2 p-3 border rounded-md">
            {#if editingId === link.id}
              <div class="space-y-2">
                <div class="space-y-1">
                  <Label for="label-{link.id}">
                    Label (used in <code>/bg <label></label></code>)
                  </Label>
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
                <div class="flex gap-2">
                  <Button
                    size="sm"
                    disabled={isSavingEdit}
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
              <div class="flex items-center justify-between gap-2">
                <div class="flex items-center gap-2 min-w-0 flex-1">
                  <Link2 class="size-4 text-muted-foreground shrink-0" />
                  <div class="min-w-0">
                    <div class="font-medium flex items-center gap-2">
                      <span class="truncate">{link.displayName}</span>
                      {#if link.isDefault}
                        <Badge variant="secondary" class="shrink-0">Default</Badge>
                      {/if}
                    </div>
                    <div class="text-xs text-muted-foreground truncate">
                      <code>{link.label}</code>
                      {#if link.platformUserId}
                        · Discord <code>{link.platformUserId}</code>
                      {/if}
                    </div>
                    {#if
                      link.isOwnedByCaller &&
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
                  <div class="flex gap-1 shrink-0">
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
    <Card.Footer class="flex flex-col gap-2 items-stretch">
      {#if config?.isOauthConfigured}
        <Button class="w-full" disabled={isLinking} onclick={handleLinkDiscord}>
          {#if isLinking}
            <Loader2 class="size-4 mr-2 animate-spin" />
          {:else}
            <Plus class="size-4 mr-2" />
          {/if}
          Link my Discord account
        </Button>
      {:else if config?.relay?.withdrawn}
        <p class="text-xs text-muted-foreground">
          Nocturne Relay does not send Discord messages for this server now. Discord alerts go to
          the fallback channels until the relay sends them again or an admin sets up a Discord bot.
        </p>
      {:else if config?.relay}
        <Button class="w-full" disabled={isLinking} onclick={() => handleRelayDiscord("link")}>
          {#if isLinking}
            <Loader2 class="size-4 mr-2 animate-spin" />
          {:else}
            <Plus class="size-4 mr-2" />
          {/if}
          Link my Discord account
        </Button>
        {#if config.relay.connectCode}
          <p class="text-xs text-muted-foreground">
            Discord goes through Nocturne Relay on this server. You can also run
            <code>/connect {config.relay.connectCode}</code> in Discord.
          </p>
        {/if}
      {:else}
        <p class="text-xs text-muted-foreground">
          Discord OAuth2 is not configured on this instance. Ask the administrator to add the
          Application ID and Client Secret under Platform &gt; Administration &gt; Integrations. The
          administrator can also set <code>DISCORD_APPLICATION_ID</code> and
          <code>DISCORD_CLIENT_SECRET</code>. Or run <code>/connect</code> directly from Discord.
        </p>
      {/if}
    </Card.Footer>
  </Card.Root>

  {#if config?.relay?.canAddBot}
    <Card.Root>
      <Card.Header>
        <Card.Title>Add the bot to a Discord server</Card.Title>
        <Card.Description>
          Add the Nocturne bot to a Discord server you manage so you can use
          <code>/bg</code> there. Nocturne Relay sends the commands from that server to this
          Nocturne server.
        </Card.Description>
      </Card.Header>
      <Card.Content>
        <Button
          variant="outline"
          disabled={isAddingBot}
          onclick={() => handleRelayDiscord("install")}
        >
          {#if isAddingBot}
            <Loader2 class="size-4 mr-2 animate-spin" />
          {/if}
          Add to a Discord server
        </Button>
      </Card.Content>
    </Card.Root>
  {:else if botInviteUrl}
    <Card.Root>
      <Card.Header>
        <Card.Title>Add the bot to a Discord server</Card.Title>
        <Card.Description>
          Invite the Nocturne bot to a Discord server you manage so you can use
          <code>/bg</code> there.
        </Card.Description>
      </Card.Header>
      <Card.Content>
        <Button href={botInviteUrl} target="_blank" rel="noopener noreferrer" variant="outline">
          Open Discord invite
        </Button>
      </Card.Content>
    </Card.Root>
  {/if}
</div>
