<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ToggleLeft from "@lucide/svelte/icons/toggle-left";
  import ToggleRight from "@lucide/svelte/icons/toggle-right";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { fingerprintArtwork } from "#lib/watercolour-icons.js";
  import { OidcProviderType, type OidcProviderResponse } from "#lib/api/index.js";
  import ProviderIcon from "#lib/components/auth/ProviderIcon.svelte";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";

  import type { Message } from "#lib/hooks/message-state.svelte.js";

  interface Props {
    message: Message | null;
    providers: OidcProviderResponse[];
    configManaged: boolean;
    loading: boolean;
    error: string | null;
    onAdd: () => void;
    onEdit: (provider: OidcProviderResponse) => void;
    onDelete: (provider: OidcProviderResponse) => void;
    onToggle: (provider: OidcProviderResponse) => void;
  }

  let {
    message,
    providers,
    configManaged,
    loading,
    error,
    onAdd,
    onEdit,
    onDelete,
    onToggle,
  }: Props = $props();
</script>

{#if !configManaged}
  <Tabs.Content value="identity-providers">
    <Card>
      <CardHeader class="flex flex-row items-center justify-between">
        <div>
          <CardTitle>Identity providers</CardTitle>
          <CardDescription>Configure OpenID Connect providers for single sign-on.</CardDescription>
        </div>
        <Button onclick={onAdd}>
          <Plus class="h-4 w-4" />
          Add provider
        </Button>
      </CardHeader>
      <CardContent class="space-y-3">
        <MessageBanner {message} />
        {#if loading}
          <div class="flex items-center justify-center py-8">
            <Loader2 class="h-6 w-6 animate-spin text-muted-foreground" />
          </div>
        {:else if error}
          <Alert.Root variant="destructive">
            <AlertTriangle class="h-4 w-4" />
            <Alert.Description>{error}</Alert.Description>
          </Alert.Root>
        {:else if providers.length === 0}
          <EmptyState art={fingerprintArtwork} title="No identity providers configured" />
        {:else}
          <div class="space-y-2">
            {#each providers as provider (provider.id)}
              <div class="flex flex-wrap items-center gap-x-3 gap-y-1 rounded-md border p-3">
                <div class="flex min-w-0 grow basis-48 items-center gap-3">
                  <ProviderIcon slug={provider.icon} />
                  <div class="min-w-0">
                    <div class="flex items-center gap-2">
                      <span class="font-medium truncate">{provider.name}</span>
                      {#if provider.isEnabled}
                        <Badge variant="secondary">Enabled</Badge>
                      {:else}
                        <Badge variant="outline">Disabled</Badge>
                      {/if}
                    </div>
                    <div class="text-xs text-muted-foreground truncate">
                      {provider.issuerUrl}
                    </div>
                    {#if provider.clientSecretUnreadable}
                      <p class="flex items-center gap-1 text-xs text-destructive">
                        <AlertTriangle class="h-3 w-3 shrink-0" />
                        {#if provider.providerType === OidcProviderType.Apple}
                          Nocturne cannot read the private key. Nobody can sign in with this
                          provider until you enter the key again.
                        {:else}
                          Nocturne cannot read the client secret. Nobody can sign in with this
                          provider until you enter the secret again.
                        {/if}
                      </p>
                    {/if}
                  </div>
                </div>
                <div class="ml-auto flex shrink-0 items-center gap-1">
                  <Button
                    variant="ghost"
                    size="icon-sm"
                    onclick={() => onToggle(provider)}
                    title={provider.isEnabled ? "Disable" : "Enable"}
                  >
                    {#if provider.isEnabled}
                      <ToggleRight class="h-4 w-4" />
                    {:else}
                      <ToggleLeft class="h-4 w-4" />
                    {/if}
                  </Button>
                  <Button
                    variant="ghost"
                    size="icon-sm"
                    onclick={() => onEdit(provider)}
                    title="Edit"
                  >
                    <Pencil class="h-4 w-4" />
                  </Button>
                  <Button
                    variant="ghost"
                    size="icon-sm"
                    onclick={() => onDelete(provider)}
                    title="Delete"
                  >
                    <Trash2 class="h-4 w-4" />
                  </Button>
                </div>
              </div>
            {/each}
          </div>
        {/if}
      </CardContent>
    </Card>
  </Tabs.Content>
{/if}
