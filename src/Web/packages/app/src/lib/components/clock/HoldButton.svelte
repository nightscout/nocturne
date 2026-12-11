<script lang="ts">
  import type { Snippet } from "svelte";
  import { Key } from "@nocturne/ui/keys";
  import { Button } from "#lib/components/ui/button/index.js";

  interface Props {
    /** What holding the button does, shown on it, e.g. "Hold to acknowledge". */
    label: string;
    /** How long a press must last before `onHeld` runs, in milliseconds. */
    holdMs?: number;
    disabled?: boolean;
    /** Runs once a press has lasted `holdMs`; a shorter press does nothing. */
    onHeld: () => void | Promise<void>;
    icon?: Snippet;
  }

  let { label, holdMs = 1500, disabled = false, onHeld, icon }: Props = $props();

  let progress = $state(0);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let frame: number | null = null;
  let startedAt = 0;

  function start() {
    if (disabled || timer !== null) return;
    startedAt = performance.now();
    timer = setTimeout(held, holdMs);
    frame = requestAnimationFrame(tick);
  }

  function tick() {
    progress = Math.min(1, (performance.now() - startedAt) / holdMs);
    frame = requestAnimationFrame(tick);
  }

  function stop() {
    if (timer !== null) clearTimeout(timer);
    if (frame !== null) cancelAnimationFrame(frame);
    timer = null;
    frame = null;
    progress = 0;
  }

  function held() {
    stop();
    void onHeld();
  }

  function isHoldKey(event: KeyboardEvent) {
    return event.key === Key.Space || event.key === Key.Enter;
  }

  function keydown(event: KeyboardEvent) {
    if (!isHoldKey(event)) return;
    event.preventDefault();
    if (!event.repeat) start();
  }

  function keyup(event: KeyboardEvent) {
    if (!isHoldKey(event)) return;
    event.preventDefault();
    stop();
  }

  function pointerdown(event: PointerEvent) {
    if (event.button !== 0) return;
    // A touch captures the pointer to the button, so no pointerleave fires when the finger slides off.
    const button = event.currentTarget;
    if (button instanceof Element && button.hasPointerCapture(event.pointerId))
      button.releasePointerCapture(event.pointerId);
    start();
  }

  function pointermove(event: PointerEvent) {
    if (timer === null || !(event.currentTarget instanceof Element)) return;
    const box = event.currentTarget.getBoundingClientRect();
    const inside =
      event.clientX >= box.left &&
      event.clientX <= box.right &&
      event.clientY >= box.top &&
      event.clientY <= box.bottom;
    if (!inside) stop();
  }

  $effect(() => {
    if (disabled) stop();
  });

  $effect(() => stop);
</script>

<Button
  type="button"
  variant="overlay"
  size="touch"
  class="relative overflow-hidden select-none touch-manipulation"
  {disabled}
  data-holding={progress > 0 ? "" : undefined}
  onpointerdown={pointerdown}
  onpointermove={pointermove}
  onpointerup={stop}
  onpointerleave={stop}
  onpointercancel={stop}
  onkeydown={keydown}
  onkeyup={keyup}
  onblur={stop}
  oncontextmenu={(event: MouseEvent) => event.preventDefault()}
>
  <span
    class="pointer-events-none absolute inset-y-0 left-0 bg-white/25"
    style:width="{progress * 100}%"
    aria-hidden="true"
    data-testid="hold-progress"
  ></span>
  <span class="relative inline-flex items-center gap-2">
    {@render icon?.()}
    {label}
  </span>
</Button>
