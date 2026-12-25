<script lang="ts">
  interface Props {
    label: string;
    value: string | null | undefined;
  }

  const { label, value }: Props = $props();
</script>

<!-- One stored value as text, inside a <dl>. -->
<div class="space-y-1">
  <dt class="text-xs text-muted-foreground">{label}</dt>
  <dd class="font-medium wrap-anywhere">
    {#if value}{value}{:else}Not set{/if}
  </dd>
</div>
