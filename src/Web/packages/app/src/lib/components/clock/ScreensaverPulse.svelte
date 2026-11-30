<script lang="ts">
  import { on } from "svelte/events";

  interface Props {
    /** Viewport coordinate where the corner hit occurred. */
    x: number;
    y: number;
    /**
     * Called when the animation ends or is cancelled, so the owner can remove
     * the pulse.
     */
    ondone: () => void;
  }

  let { x, y, ondone }: Props = $props();

  function finishWith(node: Element) {
    const offEnd = on(node, "animationend", ondone);
    const offCancel = on(node, "animationcancel", ondone);
    return () => {
      offEnd();
      offCancel();
    };
  }
</script>

<svg
  class="pointer-events-none fixed inset-0 z-30 h-full w-full"
  aria-hidden="true"
>
  <circle
    cx={x}
    cy={y}
    fill="none"
    stroke="currentColor"
    stroke-width="2"
    class="pulse text-white"
    {@attach finishWith}
  />
</svg>

<style>
  .pulse {
    animation: screensaver-pulse 1200ms ease-out forwards;
  }
  @keyframes screensaver-pulse {
    from {
      r: 0;
      opacity: 0.6;
    }
    to {
      r: 30vmax;
      opacity: 0;
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .pulse {
      r: 30vmax;
      animation-name: screensaver-pulse-still;
    }
    @keyframes screensaver-pulse-still {
      from {
        opacity: 0.6;
      }
      to {
        opacity: 0;
      }
    }
  }
</style>
