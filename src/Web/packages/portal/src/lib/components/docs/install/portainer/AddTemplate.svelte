<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";

  const templateUrl =
    "https://raw.githubusercontent.com/nightscout/nocturne/main/deploy/portainer/templates.json";
</script>

<p class="text-muted-foreground mb-4">
  In Portainer, go to
  <strong class="text-foreground">Settings &rsaquo; App Templates</strong> and set the URL to:
</p>
<CodeBlock code={templateUrl} class="mb-4" />
<p class="text-muted-foreground mb-8">
  Select <strong class="text-foreground">Save settings</strong>.
</p>
