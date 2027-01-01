<!--
  The story's one canvas of dots. At rest they are the stars; the current entry's `plot`
  registration calls them into its chart, and every change of entry flies them on from wherever
  they are.
-->
<script lang="ts">
  import { prefersReducedMotion } from "svelte/motion";
  import { MediaQuery } from "svelte/reactivity";
  import {
    registry as sharedRegistry,
    type BuildContext,
    type FieldDot,
    type Registry,
    type Target,
  } from "./dot-field.svelte.js";
  import { DotBatches, RESTING_FRAME_MS, colourAt, flightColours, settleAt } from "./dot-batch.js";
  import {
    makeStars,
    placeAt,
    planFlight,
    stateAt,
    type DotPlace,
    type DotState,
    type Flight,
    type Motion,
    type Rgb,
  } from "./field.js";
  import { FrameBudget } from "./frame-budget.js";
  import { frameSeconds } from "./frame-clock.js";
  import { readPaints, type Paint } from "./paints.js";
  import { Push, type Mouse } from "./push.js";

  interface Props {
    /** The current story entry; the field draws its registration's formation. */
    slide: object | undefined;
    dots: readonly FieldDot[];
    days: number;
    rangeLowMgdl: number;
    rangeHighMgdl: number;
    /** The chapter's daylight, 0 to 1: the stars fade as it rises. */
    light?: number;
    /** The mouse the dots make way for, read each frame; undefined while none is over the story. */
    mouse?: () => Mouse | undefined;
    registry?: Registry;
  }

  let {
    slide,
    dots,
    days,
    rangeLowMgdl,
    rangeHighMgdl,
    light = 0,
    mouse = () => undefined,
    registry = sharedRegistry,
  }: Props = $props();

  const forcedColors = new MediaQuery("forced-colors: active");
  let canvas: HTMLCanvasElement | undefined = $state();

  const stars = $derived(makeStars(dots.length, 2026));
  const push = $derived(new Push(dots.length));
  const motion: Motion = $derived(prefersReducedMotion.current ? "fade" : "fly");

  /** The current entry's registration. Another slide's coming or going leaves it as it is. */
  const current = $derived(slide ? registry.for(slide) : undefined);
  const over = $derived(current?.over ?? false);

  let flights: Flight[] = [];
  let startedAt = 0;
  let restsAt = 0;
  let colours = flightColours([]);
  let flightMotion: Motion = "fly";
  let paints: Partial<Record<Paint, Rgb>> = {};
  /** Starts the draw loop again after it stopped at rest. */
  let wake = () => {};
  const budget = new FrameBudget();
  /**
   * Once a device falls behind: the canvas at 1x and the field at rest drawn less often, for the
   * rest of the story.
   */
  let cheap = false;

  function starState(i: number): DotState {
    const s = stars[i]!;
    return {
      x: s.u * innerWidth,
      y: s.v * innerHeight,
      r: s.r,
      c: paints.white ?? [255, 255, 255],
      a: s.a,
    };
  }

  function currentState(i: number, now: number): DotState {
    const flight = flights[i];
    return flight ? stateAt(flight, now - startedAt, flightMotion) : starState(i);
  }

  function retarget() {
    if (!canvas) return;
    const host = canvas.parentElement ?? document.documentElement;
    const style = getComputedStyle(host);
    paints = readPaints(host, {
      white: style.color,
      accent: style.getPropertyValue("--drawn-accent"),
      gold: style.getPropertyValue("--drawn-gold"),
    });
    const reg = current;
    const box = reg?.el.getBoundingClientRect();
    let targets: (Target | null)[] = [];
    if (reg && box && box.width > 0) {
      const ctx: BuildContext = {
        w: box.width,
        h: box.height,
        dots,
        days,
        range: { low: rangeLowMgdl, high: rangeHighMgdl },
        skyAt: (i) => ({
          x: stars[i]!.u * innerWidth - box.left,
          y: stars[i]!.v * innerHeight - box.top,
        }),
      };
      targets = reg
        .build(ctx)
        .map((t) => (t ? { ...t, x: t.x + box.left, y: t.y + box.top } : null));
    }
    const now = performance.now();
    const viewport = { w: innerWidth, h: innerHeight };
    const next: Flight[] = [];
    for (let i = 0; i < dots.length; i++) {
      const target = targets[i];
      const from = currentState(i, now);
      const to: DotState = target
        ? {
            x: target.x,
            y: target.y,
            r: target.r,
            c: paints[target.c] ?? [255, 255, 255],
            a: target.a,
          }
        : starState(i);
      next.push(planFlight(from, to, stars[i]!, viewport, target?.o, !target, motion));
    }
    flights = next;
    startedAt = now;
    restsAt = now + settleAt(next, motion);
    colours = flightColours(next);
    flightMotion = motion;
    wake();
  }

  // A new registration for the entry, the sky's light, or forced colors, sends the dots off again once the
  // entry's box is laid out and the fonts a digits formation measures have loaded.
  $effect(() => {
    void current;
    void light;
    void forcedColors.current;
    void dots;
    let live = true;
    const frame = requestAnimationFrame(() => {
      void document.fonts.ready.then(() => {
        if (live) retarget();
      });
    });
    return () => {
      live = false;
      cancelAnimationFrame(frame);
    };
  });

  $effect(() => {
    if (!canvas) return;
    const cv = canvas;
    const g = cv.getContext("2d");
    if (!g) return;
    const reduced = motion === "fade";
    const starFade = Math.max(0, 1 - light * 1.25);
    let frame = 0;

    // Setting a canvas's size clears it and its context even when the size is the same.
    const resize = () => {
      const dpr = cheap ? 1 : Math.min(2, devicePixelRatio || 1);
      const width = Math.round(innerWidth * dpr);
      const height = Math.round(innerHeight * dpr);
      if (cv.width !== width || cv.height !== height) {
        cv.width = width;
        cv.height = height;
      }
      g.setTransform(dpr, 0, 0, dpr, 0, 0);
    };

    /** Where and how bright a dot is drawn this frame; one object, reused for every dot. */
    const at = { a: 0, x: 0, y: 0 };
    const breathe = (i: number, flight: Flight, time: number, st: DotPlace) => {
      const s = stars[i]!;
      at.a = st.a;
      at.x = st.x;
      at.y = st.y;
      if (flight.sky) {
        at.a *=
          starFade *
          (reduced ? 1 : 0.75 + 0.25 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle));
      } else if (!reduced) {
        at.x += 0.5 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle);
        at.y += 0.5 * Math.cos(time * ((Math.PI * 2) / (s.period * 1.3)) + s.twinkle);
      }
      at.a = Math.min(1, at.a);
      return at;
    };

    const batches = new DotBatches();
    // One fill per dot: the GPU draws a lone circle quickly, but one path of many circles slowly.
    const fill = () => {
      batches.forEach((colour, alpha, xyr) => {
        g.globalAlpha = alpha;
        g.fillStyle = colours.colours[colour]!;
        for (let k = 0; k < xyr.length; k += 3) {
          g.beginPath();
          g.arc(xyr[k]!, xyr[k + 1]!, xyr[k + 2]!, 0, Math.PI * 2);
          g.fill();
        }
      });
    };

    /** This frame's push: where the mouse is and the seconds since the frame before. */
    let pushing = false;
    let near: Mouse | undefined;
    let seconds = 0;
    const shown = (i: number, flight: Flight, time: number, st: DotPlace) => {
      breathe(i, flight, time, st);
      if (pushing) push.apply(i, at, near, seconds);
      return at;
    };

    const place: DotPlace = { x: 0, y: 0, r: 0, a: 0 };
    const drawFlying = (time: number, elapsed: number) => {
      batches.reset(colours.colours.length);
      for (let i = 0; i < flights.length; i++) {
        if (!stars[i]) continue;
        const flight = flights[i]!;
        const mix = placeAt(place, flight, elapsed, flightMotion);
        const { a, x, y } = shown(i, flight, time, place);
        batches.add(colourAt(colours, i, mix), a, x, y, Math.max(0.3, place.r));
      }
      fill();
    };

    const drawResting = (time: number) => {
      batches.reset(colours.colours.length);
      for (let i = 0; i < flights.length; i++) {
        if (!stars[i]) continue;
        const flight = flights[i]!;
        const { a, x, y } = shown(i, flight, time, flight.to);
        batches.add(colourAt(colours, i, 1), a, x, y, Math.max(0.3, flight.to.r));
      }
      fill();
    };

    let drawnAt = -Infinity;
    const draw = (now: number) => {
      frame = 0;
      if (!cheap && budget.frame(now)) {
        cheap = true;
        resize();
      }
      const atRest = now >= restsAt;
      const slow = atRest && !reduced && !push.displaced;
      if (slow && now - drawnAt < (cheap ? RESTING_FRAME_MS * 2 : RESTING_FRAME_MS)) {
        frame = requestAnimationFrame(draw);
        return;
      }
      seconds = frameSeconds(drawnAt, now);
      drawnAt = now;
      near = reduced ? undefined : mouse();
      pushing = !reduced && push.startFrame(near);
      g.clearRect(0, 0, innerWidth, innerHeight);
      if (atRest) drawResting(now / 1000);
      else drawFlying(now / 1000, now - startedAt);
      // In reduced motion a field at rest does not change until the next retarget, resize or light.
      if (!(atRest && reduced)) frame = requestAnimationFrame(draw);
    };

    const start = () => {
      cancelAnimationFrame(frame);
      if (!document.hidden) frame = requestAnimationFrame(draw);
    };
    const onResize = () => {
      resize();
      retarget();
    };

    resize();
    wake = start;
    start();
    addEventListener("resize", onResize);
    document.addEventListener("visibilitychange", start);
    return () => {
      wake = () => {};
      cancelAnimationFrame(frame);
      removeEventListener("resize", onResize);
      document.removeEventListener("visibilitychange", start);
    };
  });
</script>

<canvas
  bind:this={canvas}
  class={["pointer-events-none fixed inset-0 size-full", over ? "z-[3]" : "z-[1]"]}
  aria-hidden="true"
></canvas>
