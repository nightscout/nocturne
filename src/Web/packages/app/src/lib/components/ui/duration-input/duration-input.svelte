<script lang="ts">
  import { untrack } from "svelte";
  import { TrackerMode } from "#lib/api/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import HelpCircle from "@lucide/svelte/icons/circle-question-mark";
  import { cn } from "#lib/utils/index.js";
  import { daysText, hoursText } from "#lib/utils/count-phrases.svelte.js";

  interface Props {
    /** The computed hours value (bindable) */
    value?: number | undefined;
    /** Placeholder text */
    placeholder?: string;
    /** Additional CSS classes */
    class?: string;
    /** ID for the input */
    id?: string;
    /** Disabled state */
    disabled?: boolean;
    /** Callback when value changes (alternative to bind:value) */
    onchange?: (value: number | undefined) => void;
    /** Tracker mode for display formatting */
    mode?: TrackerMode;
    /** Lifespan hours for negative threshold validation (Duration mode only) */
    lifespanHours?: number | undefined;
  }

  let {
    value = $bindable(undefined),
    placeholder = "e.g., 7x24 or 168",
    class: className,
    id,
    disabled = false,
    onchange,
    mode = TrackerMode.Duration,
    lifespanHours,
  }: Props = $props();

  let inputValue = $state(untrack(() => (value === undefined ? "" : String(value))));
  // Lifespans and thresholds are stored as whole hours.
  let parseError = $state<"format" | "fraction" | null>(null);
  let inputRef = $state<HTMLInputElement | null>(null);

  const parseErrorMessage = $derived(
    parseError === "fraction"
      ? "Use a whole number of hours."
      : parseError === "format"
        ? "Invalid format. Try: 168, 7x24, 7d, or 1w"
        : null
  );

  // `value` keeps the last entry that parsed, so an entry that does not must stop the form.
  $effect(() => {
    inputRef?.setCustomValidity(parseErrorMessage ?? "");
  });

  // The text is the person's own while it reads as the value: "10d" stays "10d". A value set from
  // outside replaces it. A text that does not parse stays, since `value` is then the last one that did.
  $effect(() => {
    const current = value;
    untrack(() => {
      if (parseError !== null) return;
      const parsed = parseExpression(inputValue);
      const entered = parsed === null ? undefined : Math.round(parsed);
      if (entered !== current) inputValue = current === undefined ? "" : String(current);
    });
  });

  /**
   * Parse duration expression and return hours. Supports:
   *
   * - Plain numbers: 168 → 168, -24 → -24
   * - Multiplication: 7x24, 7*24, 7 x 24, 7 * 24 → 168
   * - Days: 7d, 7 days, 7 day → 168, -2d → -48
   * - Weeks: 1w, 1 week, 1 weeks → 168, -1w → -168
   * - Hours explicit: 168h, 168 hours, -24h → -24
   */
  /* eslint-disable security/detect-unsafe-regex -- each pattern is anchored and its repeated
     group opens with a literal ".", so a match has one parse and cannot backtrack. */
  function parseExpression(expr: string): number | null {
    if (!expr || expr.trim() === "") return null;

    const trimmed = expr.trim().toLowerCase();

    // Check for negative prefix
    const isNegative = trimmed.startsWith("-");
    const absExpr = isNegative ? trimmed.slice(1) : trimmed;

    let result: number | null = null;

    // Plain number
    if (/^\d+(\.\d+)?$/.test(absExpr)) {
      result = parseFloat(absExpr);
    }
    // Multiplication expression: 7x24, 7*24, 7 x 24, 7 * 24
    else {
      const multiplyMatch = absExpr.match(
        /^(\d+(?:\.\d+)?)\s*[x*×]\s*(\d+(?:\.\d+)?)$/
      );
      if (multiplyMatch) {
        result = parseFloat(multiplyMatch[1]) * parseFloat(multiplyMatch[2]);
      }
    }

    // Days: 7d, 7 days, 7day
    if (result === null) {
      const daysMatch = absExpr.match(/^(\d+(?:\.\d+)?)\s*d(?:ays?)?$/);
      if (daysMatch) {
        result = parseFloat(daysMatch[1]) * 24;
      }
    }

    // Weeks: 1w, 1 week, 1weeks
    if (result === null) {
      const weeksMatch = absExpr.match(/^(\d+(?:\.\d+)?)\s*w(?:eeks?)?$/);
      if (weeksMatch) {
        result = parseFloat(weeksMatch[1]) * 24 * 7;
      }
    }

    // Hours explicit: 168h, 168 hours
    if (result === null) {
      const hoursMatch = absExpr.match(/^(\d+(?:\.\d+)?)\s*h(?:ours?)?$/);
      if (hoursMatch) {
        result = parseFloat(hoursMatch[1]);
      }
    }

    if (result === null) return null;
    return isNegative ? -result : result;
  }
  /* eslint-enable security/detect-unsafe-regex */

  function handleInput() {
    const parsed = parseExpression(inputValue);
    const hours = parsed === null ? null : Math.round(parsed);
    if (parsed !== null && hours !== null && Math.abs(parsed - hours) < 1e-9) {
      value = hours;
      onchange?.(hours);
      parseError = null;
    } else if (inputValue.trim() === "") {
      value = undefined;
      onchange?.(undefined);
      parseError = null;
    } else {
      parseError = parsed === null ? "format" : "fraction";
    }
  }

  /**
   * Format hours with smart day/hour display
   * <= 48 hours: show hours only
   * < 360 hours (15 days): show days + hours
   * >= 360 hours: show days only
   */
  function formatHours(hours: number): string {
    const absHours = Math.abs(hours);

    if (absHours <= 48) {
      return hoursText(absHours);
    }

    const days = Math.floor(absHours / 24);
    const remainingHours = Math.floor(absHours % 24);

    if (absHours >= 360) {
      // 15+ days: show days only
      return daysText(days);
    }

    // Show days + hours (omit hours if 0)
    if (remainingHours === 0) {
      return daysText(days);
    }
    return `${daysText(days)} ${hoursText(remainingHours)}`;
  }

  // Computed display value
  const computedHours = $derived(value !== undefined ? value : null);
  const showComputed = $derived(
    computedHours !== null &&
      inputValue.trim() !== "" &&
      inputValue.trim() !== String(computedHours)
  );

  // Validation for negative thresholds in Duration mode
  const exceedsLifespan = $derived(
    mode === TrackerMode.Duration &&
      value !== undefined &&
      value < 0 &&
      lifespanHours !== undefined &&
      Math.abs(value) >= lifespanHours
  );

  // Effective hours for Duration mode negative thresholds
  const effectiveHours = $derived.by(() => {
    if (value === undefined) return null;
    if (mode === TrackerMode.Event) return null; // Event mode doesn't need this
    if (value >= 0) return null; // Positive values don't need effective calculation
    if (lifespanHours === undefined) return null;
    return lifespanHours + value;
  });
</script>

<div class="space-y-1">
  <div class="relative">
    <Input
      bind:ref={inputRef}
      {id}
      {disabled}
      bind:value={inputValue}
      oninput={handleInput}
      {placeholder}
      class={cn("pr-10", parseError && "border-destructive", className)}
      aria-invalid={parseError !== null}
    />
    <Tooltip.Root>
      <Tooltip.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button
            {...props}
            variant="ghost"
            size="icon"
            type="button"
            class="absolute right-1 top-1/2 -translate-y-1/2 h-7 w-7 text-muted-foreground hover:text-foreground"
            tabindex={-1}
          >
            <HelpCircle class="h-4 w-4" />
            <span class="sr-only">Show supported formats</span>
          </Button>
        {/snippet}
      </Tooltip.Trigger>
      <Tooltip.Content side="top" class="max-w-xs">
        <p class="font-medium mb-1">Supported formats:</p>
        <ul class="text-sm space-y-0.5">
          <li>
            <code class="bg-muted px-1 rounded">168</code>:
            plain hours
          </li>
          <li>
            <code class="bg-muted px-1 rounded">7x24</code>
            or
            <code class="bg-muted px-1 rounded">7*24</code>:
            multiplication
          </li>
          <li>
            <code class="bg-muted px-1 rounded">7d</code>
            or
            <code class="bg-muted px-1 rounded">7 days</code>:
            days to hours
          </li>
          <li>
            <code class="bg-muted px-1 rounded">1w</code>
            or
            <code class="bg-muted px-1 rounded">1 week</code>:
            weeks to hours
          </li>
          <li>
            <code class="bg-muted px-1 rounded">-24</code>
            or
            <code class="bg-muted px-1 rounded">-2d</code>:
            before expiration/event
          </li>
        </ul>
      </Tooltip.Content>
    </Tooltip.Root>
  </div>
  {#if showComputed && computedHours !== null}
    <p class="text-sm text-muted-foreground px-1">
      {#if mode === TrackerMode.Event}
        {#if computedHours < 0}
          = <span class="font-medium">{formatHours(computedHours)}</span> before event
        {:else}
          = <span class="font-medium">{formatHours(computedHours)}</span> after event
        {/if}
      {:else if computedHours < 0 && lifespanHours !== undefined}
        = <span class="font-medium">{formatHours(effectiveHours ?? 0)}</span>
        <span class="text-muted-foreground/70">
          ({formatHours(Math.abs(computedHours))} before expiration)
        </span>
      {:else}
        = <span class="font-medium">{formatHours(computedHours)}</span>
      {/if}
    </p>
  {/if}
  {#if exceedsLifespan}
    <p class="text-sm text-destructive px-1">
      Exceeds tracker lifespan
    </p>
  {:else if parseErrorMessage}
    <p class="text-sm text-destructive px-1">
      {parseErrorMessage}
    </p>
  {/if}
</div>
