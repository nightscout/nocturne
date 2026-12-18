<script lang="ts">
  import { resolve } from "$app/paths";

  let { teamId }: { teamId: string } = $props();
</script>

<p class="text-sm text-muted-foreground">
  Only a manager of the team can see this page.
  <a
    class="underline underline-offset-4"
    href={resolve("/(authenticated)/people/teams/[teamId]", { teamId })}
  >
    Go to your access
  </a>
</p>
