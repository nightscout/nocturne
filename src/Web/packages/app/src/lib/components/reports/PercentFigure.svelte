<script lang="ts">
  import { percentFigure } from "#lib/utils/formatting.js";

  interface Props {
    value: number | null | undefined;
    digits: number;
    /** What stands in place of a missing figure. */
    placeholder?: string;
    /** The classes of the percent sign, which is set apart from the number. */
    signClass?: string;
  }

  let {
    value,
    digits,
    placeholder = "\u2013",
    signClass = "text-sm font-normal text-muted-foreground",
  }: Props = $props();

  const figure = $derived(value == null ? null : percentFigure(value, digits));
</script>

{figure ? figure.text : placeholder}{#if figure?.sign}
  <span class={signClass}>{figure.sign}</span>
{/if}
