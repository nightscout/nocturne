<script lang="ts">
  import { COMPUTERS, type Computer } from "./computer-of.js";
  import { computer, computerNames } from "./computer.svelte.js";

  /** The words of each system, inside a sentence. Without a choice, each one names its systems. */
  interface Props extends Record<Computer, string> {
    /** What a person types or sees as code. */
    code?: boolean;
  }

  let { code = false, ...words }: Props = $props();

  const shown = $derived(
    [...new Set(COMPUTERS.map((system) => words[system]))]
      .map((text) => ({ text, systems: COMPUTERS.filter((system) => words[system] === text) }))
      .filter(({ systems }) => computer.shows(systems))
      .map(({ text, systems }, index, { length }) => ({
        text,
        before: index > 0 ? " or " : "",
        after: length > 1 ? ` (${computerNames(systems)})` : "",
      }))
  );
</script>

{#each shown as { text, before, after } (text)}
  {before}{#if code}<code>{text}</code>{:else}<strong>{text}</strong>{/if}{after}
{/each}
