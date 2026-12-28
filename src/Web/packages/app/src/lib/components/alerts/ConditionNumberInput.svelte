<script lang="ts">
  import { Input, type InputSize } from "#lib/components/ui/input/index.js";

  interface Props {
    /** The accessible name, when no `<label>` names `id`. */
    label?: string;
    id?: string;
    /** The stored number, as the person reads it. */
    value: number | undefined;
    onChange: (entered: number) => void;
    /**
     * Stores that there is no number, where a condition can go without one. Without it an emptied
     * field stores nothing, and shows the stored number again when the person leaves it.
     */
    onClear?: () => void;
    /** For a value rather than a short count of minutes. */
    wide?: boolean;
    size?: InputSize;
    /** Replaces the width of a field in a row of conditions. */
    class?: string;
    step?: number;
    min?: number;
    max?: number;
    placeholder?: string;
    disabled?: boolean;
    testid?: string;
  }

  let {
    label,
    id,
    value,
    onChange,
    onClear,
    wide = false,
    size = "sm",
    class: className = wide ? "w-20 text-right tabular-nums" : "w-16 text-right tabular-nums",
    step,
    min,
    max,
    placeholder,
    disabled,
    testid,
  }: Props = $props();

  // The text is the person's own until they leave the field, so a stored number that differs from
  // it (rounded, clamped, or not taken) does not replace it under the cursor.
  let typed = $state<string | null>(null);

  function enter(text: string): void {
    typed = text;
    // An empty string is 0 to `Number`, and a low limit of 0 never alerts.
    if (text.trim() === "") {
      onClear?.();
      return;
    }
    const entered = Number(text);
    if (Number.isFinite(entered)) onChange(entered);
  }
</script>

<Input
  type="number"
  aria-label={label}
  aria-invalid={typed === "" && onClear === undefined}
  {id}
  {size}
  class={className}
  value={typed ?? value ?? ""}
  {step}
  {min}
  {max}
  {placeholder}
  {disabled}
  data-testid={testid}
  oninput={(e: Event & { currentTarget: HTMLInputElement }) => enter(e.currentTarget.value)}
  onblur={() => (typed = null)}
/>
