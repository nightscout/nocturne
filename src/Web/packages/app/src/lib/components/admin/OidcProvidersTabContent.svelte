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
  import type { OidcProviderResponse } from "#lib/api/index.js";
  import ProviderIcon from "#lib/components/auth/ProviderIcon.svelte";

  import type { ProviderActionNotice } from "./provider-action.svelte";

  interface Props {
    notice: ProviderActionNotice | null;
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
    notice,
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
        {#if notice}
          <Alert.Root variant={notice.failed ? "destructive" : "default"}>
            <AlertTriangle class="h-4 w-4" />
            <Alert.Description>{notice.text}</Alert.Description>
          </Alert.Root>
        {/if}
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
              <div class="flex items-center justify-between gap-3 rounded-md border p-3">
                <div class="flex items-center gap-3 min-w-0">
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
                  </div>
                </div>
                <div class="flex items-center gap-1 shrink-0">
                  <Button
                    variant="ghost"
                    size="sm"
                    onclick={() => onToggle(provider)}
                    title={provider.isEnabled ? "Disable" : "Enable"}
                  >
                    {#if provider.isEnabled}
                      <ToggleRight class="h-4 w-4" />
                    {:else}
                      <ToggleLeft class="h-4 w-4" />
                    {/if}
                  </Button>
                  <Button variant="ghost" size="sm" onclick={() => onEdit(provider)} title="Edit">
                    <Pencil class="h-4 w-4" />
                  </Button>
                  <Button
                    variant="ghost"
                    size="sm"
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
