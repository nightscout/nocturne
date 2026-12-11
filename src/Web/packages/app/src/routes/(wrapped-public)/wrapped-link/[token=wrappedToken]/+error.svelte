<!-- Every link that serves nothing lands here: unknown, deleted, past its end date, or a snapshot this page cannot read. -->
<script lang="ts">
  import { DeadEndCard } from "#lib/components/shared/index.js";
  import Link2Off from "@lucide/svelte/icons/link-2-off";
</script>

<svelte:head>
  <title>Link not working</title>
  <meta name="robots" content="noindex, nofollow, noarchive" />
</svelte:head>

<DeadEndCard icon={Link2Off} title="This link is not working">
  <p>
    Possible causes: the person who shared the link deleted it, or the link is past its end date.
    The service can also be temporarily unavailable.
  </p>
  <p>Ask the person who shared it for a new link.</p>
</DeadEndCard>
