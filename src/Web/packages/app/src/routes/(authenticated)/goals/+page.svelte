<script lang="ts">
  import GoalsPage from "#lib/components/goals/GoalsPage.svelte";

  const { data } = $props();
</script>

<GoalsPage first={data.first} />
