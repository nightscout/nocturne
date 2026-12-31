<script lang="ts">
  import { DashboardOnPhone } from "./is-mobile.svelte.js";

  const { servedWide }: { servedWide: boolean } = $props();
  const onPhone = new DashboardOnPhone(() => servedWide);
  const first = onPhone.current;
</script>

<p>first {first}, now {onPhone.current}</p>
