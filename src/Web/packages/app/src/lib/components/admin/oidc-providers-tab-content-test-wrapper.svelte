<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import OidcProvidersTabContent from "./OidcProvidersTabContent.svelte";
  import type { OidcProviderResponse } from "@nocturne/api-client";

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

<Tabs.Root value="identity-providers">
  <OidcProvidersTabContent
    {notice}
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
