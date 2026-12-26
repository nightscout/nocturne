<!--
  A field of a condition that never goes without a value: emptied, it stores nothing, and shows the
  stored value again when the person leaves it.
-->
<script lang="ts">
  import { Input } from "@nocturne/ui/ui/input";

  interface Props {
    type: "number" | "time";
    label: string;
    /** The stored value, as the person reads it. */
    value: number | string;
    /** Hears what the person entered, never an empty text. */
    onenter: (text: string) => void;
    class: string;
    step?: string;
    min?: string;
  }

  let { type, label, value, onenter, class: className, step, min }: Props = $props();

  // The person's own text until they leave the field, so a stored value that differs from it, rounded
  // or not taken, does not replace it under the cursor.
  let typed = $state<string | null>(null);

  function enter(text: string): void {
    typed = text;
    if (text !== "") onenter(text);
  }
</script>

<Input
  {type}
  size="xs"
  aria-label={label}
  class={className}
  value={typed ?? value}
  {step}
  {min}
  oninput={(e: Event & { currentTarget: HTMLInputElement }) => enter(e.currentTarget.value)}
  onblur={() => (typed = null)}
/>
