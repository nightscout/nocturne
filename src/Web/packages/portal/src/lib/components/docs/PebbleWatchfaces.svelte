<script lang="ts">
  import inRange from "#lib/assets/pebble/emery_in-range.png";
  import high from "#lib/assets/pebble/emery_high.png";
  import low from "#lib/assets/pebble/emery_low.png";
</script>

<div class="not-prose my-6 flex flex-wrap gap-4">
  <img
    src={inRange}
    width="200"
    height="228"
    class="rounded-lg"
    alt="The watchface with a glucose of 117 in range, a flat trend arrow, a graph, and insulin and carbs on board"
  />
  <img
    src={high}
    width="200"
    height="228"
    class="rounded-lg"
    alt="The watchface with a high glucose of 11.8 on a blue background and a rising trend arrow"
  />
  <img
    src={low}
    width="200"
    height="228"
    class="rounded-lg"
    alt="The watchface with a low glucose of 66 on a red background and a falling trend arrow"
  />
</div>
