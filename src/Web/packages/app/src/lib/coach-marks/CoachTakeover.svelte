<!--
  Puts the coach marks in the shell's takeover queue: they wait while another takeover is on
  screen, and the surfaces ranked below them wait until the marks have said whether this page has a
  tip to show. Renders nothing.
-->
<script lang="ts">
  import { getCoachMarkContext } from "@nocturne/coach";
  import { getTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";

  const coach = getCoachMarkContext();
  const slot = getTakeoverQueue()?.request({
    id: "coach",
    wants: () => (coach.busy ? true : coach.settled ? coach.pending : undefined),
  });

  $effect.pre(() => {
    coach.setHeld(slot ? !slot.granted : false);
  });
</script>
