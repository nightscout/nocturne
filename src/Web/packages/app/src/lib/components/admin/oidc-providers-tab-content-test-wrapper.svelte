<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import OidcProvidersTabContent from "./OidcProvidersTabContent.svelte";
  import type { OidcProviderResponse } from "@nocturne/api-client";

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

<Tabs.Root value="identity-providers">
  <OidcProvidersTabContent
    {message}
    {providers}
    {configManaged}
    {loading}
    {error}
    {onAdd}
    {onEdit}
    {onDelete}
    {onToggle}
  />
</Tabs.Root>
