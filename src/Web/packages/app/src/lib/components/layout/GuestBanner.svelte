<script lang="ts">
  import Eye from "@lucide/svelte/icons/eye";
  import { Banner } from "#lib/components/ui/banner/index.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { formatCountdown } from "#lib/utils/duration.svelte.js";

  interface Props {
    expiresAt: string;
  }

  const { expiresAt }: Props = $props();

  const now = new Now(60_000);

  const remaining = $derived.by(() => {
    const left = formatCountdown(expiresAt, now.current);
    return left === null ? "Expired" : `${left} remaining`;
  });
</script>

<Banner variant="warning">
  <div class="flex items-center gap-2">
    <Eye class="h-4 w-4 shrink-0" />
    <span>Guest access: read only</span>
  </div>
  <span class="shrink-0 font-medium">{remaining}</span>
</Banner>
