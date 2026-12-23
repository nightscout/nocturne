<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    initiateDiscordLink,
    initiateRelayDiscord,
    type getDiscordConfig,
    type RelayDiscordRefusal,
  } from "./discord.remote";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

  let { config }: { config: Awaited<ReturnType<typeof getDiscordConfig>> | undefined } = $props();

  let isLinking = $state(false);
  let isAddingBot = $state(false);
  let actionError = $state<string | null>(null);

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
        return "Could not determine tenant slug from current host.";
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

<Card.Root>
  <Card.Header>
    <Card.Title>Discord</Card.Title>
    <Card.Description>
      Link your Discord account to query glucose and receive alerts in Discord.
    </Card.Description>
  </Card.Header>
  <Card.Content class="flex flex-col gap-2">
    {#if actionError}
      <p class="text-sm text-destructive" role="alert">{actionError}</p>
    {/if}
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
  </Card.Content>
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
