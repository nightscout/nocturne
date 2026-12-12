<script lang="ts">
  import { DeadEndCard } from "#lib/components/shared/index.js";
  import Link2Off from "@lucide/svelte/icons/link-2-off";
</script>

<svelte:head>
  <title>Share link not working</title>
  <meta name="robots" content="noindex, nofollow" />
</svelte:head>

<DeadEndCard icon={Link2Off} title="This share link is not working">
  <!-- A rotated link, an inactive tenant and an API that is briefly unready all land here and
       are indistinguishable from the browser, so the copy names none of them. Prompting for a
       replacement link first would be actively harmful: rotating is how the owner would supply
       one, and it permanently breaks the link for every other recipient. -->
  <p>
    Possible causes: the owner turned off or replaced the link, or the service is temporarily
    unavailable.
  </p>
  <p>
    Try again in a few minutes. If it still does not work, ask the person who shared it to check the
    link.
  </p>
</DeadEndCard>
