<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import UsageReportTabContent from "./UsageReportTabContent.svelte";
  import type { UsageReportStatus } from "@nocturne/api-client";

  interface Props {
    status: UsageReportStatus | null;
    loading?: boolean;
    error?: string | null;
    onSetOptOut?: (optedOut: boolean) => Promise<void>;
  }

  let { status, loading = false, error = null, onSetOptOut = async () => {} }: Props = $props();
</script>

<Tabs.Root value="usage-report">
  <UsageReportTabContent {status} {loading} {error} {onSetOptOut} onRetry={() => {}} />
</Tabs.Root>
