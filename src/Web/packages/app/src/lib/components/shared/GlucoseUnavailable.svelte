<script lang="ts">
  interface Props {
    failed: boolean;
    empty: string;
    class?: string;
  }

  const { failed, empty, class: className }: Props = $props();
</script>

<span class={className}>{failed ? "Could not load the glucose readings." : empty}</span>
