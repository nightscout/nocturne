<script lang="ts">
  import type { Snippet } from "svelte";
  import ChoiceOnly from "../choice/ChoiceOnly.svelte";
  import type { Computer } from "./computer-of.js";
  import { computer, computerNames } from "./computer.svelte.js";

  interface Props {
    /** The systems this content is for. */
    on: readonly Computer[];
    children: Snippet;
  }

  let { on, children }: Props = $props();
</script>

<ChoiceOnly choice={computer} values={on} label={computerNames(on)} {children} />
