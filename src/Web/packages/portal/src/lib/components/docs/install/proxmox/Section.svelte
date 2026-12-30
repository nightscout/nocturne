<script lang="ts">
  import { bodies } from "./bodies.js";

  interface Props {
    /** The id of the section, as its heading has it. */
    id: string;
  }

  let { id }: Props = $props();

  const Body = $derived(bodies[id]);
</script>

<!-- The page imports this one, because a page that a person can contribute to imports no markdown. -->
<Body />
