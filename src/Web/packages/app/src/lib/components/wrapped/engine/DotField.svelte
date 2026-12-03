<!--
  The story's one canvas of dots. At rest they are the stars; the current entry's `plot`
  registration calls them into its chart, and every change of entry flies them on from wherever
  they are.
-->
<script lang="ts">
  import { prefersReducedMotion } from "svelte/motion";
  import {
    PAINT_SOURCES,
    registry as sharedRegistry,
    type BuildContext,
    type FieldDot,
    type Paint,
    type Registry,
    type Target,
  } from "./dot-field.svelte.js";
  import { makeStars, planFlight, stateAt, type DotState, type Flight, type Motion, type Rgb } from "./field.js";

  interface Props {
    /** The current story entry; the field draws its registration's formation. */
    slide: object | undefined;
    dots: readonly FieldDot[];
    days: number;
    rangeLowMgdl: number;
    rangeHighMgdl: number;
    /** The chapter's daylight, 0 to 1: the stars fade as it rises. */
    light?: number;
    registry?: Registry;
  }

  let {
    slide,
    dots,
    days,
    rangeLowMgdl,
    rangeHighMgdl,
    light = 0,
    registry = sharedRegistry,
  }: Props = $props();

  let canvas: HTMLCanvasElement | undefined = $state();

  const stars = $derived(makeStars(dots.length, 2026));
  const motion: Motion = $derived(prefersReducedMotion.current ? "fade" : "fly");

  let flights: Flight[] = [];
  let startedAt = 0;
  let flightMotion: Motion = "fly";
  let paints: Partial<Record<Paint, Rgb>> = {};

  function readPaints(host: Element): Record<Paint, Rgb> {
    const probe = document.createElement("canvas").getContext("2d", { willReadFrequently: true })!;
    const style = getComputedStyle(host);
    const read = (css: string): Rgb => {
      probe.clearRect(0, 0, 1, 1);
      probe.fillStyle = "#fff";
      probe.fillStyle = css.trim() || "#fff";
      probe.fillRect(0, 0, 1, 1);
      const [r, g, b] = probe.getImageData(0, 0, 1, 1).data;
      return [r!, g!, b!];
    };
    const entries = (Object.entries(PAINT_SOURCES) as [Paint, string | Rgb][]).map(([paint, source]) => [
      paint,
      typeof source === "string" ? read(style.getPropertyValue(source)) : source,
    ]);
    return Object.fromEntries(entries) as Record<Paint, Rgb>;
  }

  function starState(i: number): DotState {
    const s = stars[i]!;
    return { x: s.u * innerWidth, y: s.v * innerHeight, r: s.r, c: paints.white ?? [255, 255, 255], a: s.a };
  }

  function currentState(i: number, now: number): DotState {
    const flight = flights[i];
    return flight ? stateAt(flight, now - startedAt, flightMotion) : starState(i);
  }

  function retarget() {
    if (!canvas) return;
    paints = readPaints(canvas.parentElement ?? document.documentElement);
    const reg = slide ? registry.for(slide) : undefined;
    const box = reg?.el.getBoundingClientRect();
    let targets: (Target | null)[] = [];
    if (reg && box && box.width > 0) {
      const ctx: BuildContext = {
        w: box.width,
        h: box.height,
        dots,
        days,
        range: { low: rangeLowMgdl, high: rangeHighMgdl },
        skyAt: (i) => ({ x: stars[i]!.u * innerWidth - box.left, y: stars[i]!.v * innerHeight - box.top }),
      };
      targets = reg.build(ctx).map((t) => (t ? { ...t, x: t.x + box.left, y: t.y + box.top } : null));
    }
    const now = performance.now();
    const viewport = { w: innerWidth, h: innerHeight };
    const next: Flight[] = [];
    for (let i = 0; i < dots.length; i++) {
      const target = targets[i];
      const from = currentState(i, now);
      const to: DotState = target
        ? { x: target.x, y: target.y, r: target.r, c: paints[target.c] ?? [255, 255, 255], a: target.a }
        : starState(i);
      next.push(planFlight(from, to, stars[i]!, viewport, target?.o, !target, motion));
    }
    flights = next;
    startedAt = now;
    flightMotion = motion;
  }

  // A new entry, its formation changing, or the sky's light sends the dots off again once the
  // entry's box is laid out and the fonts a digits formation measures have loaded.
  $effect(() => {
    void registry.regs;
    void slide;
    void light;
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

    const resize = () => {
      const dpr = Math.min(2, devicePixelRatio || 1);
      cv.width = Math.round(innerWidth * dpr);
      cv.height = Math.round(innerHeight * dpr);
      g.setTransform(dpr, 0, 0, dpr, 0, 0);
    };

    const draw = (now: number) => {
      g.clearRect(0, 0, innerWidth, innerHeight);
      const time = now / 1000;
      const elapsed = now - startedAt;
      for (let i = 0; i < flights.length; i++) {
        const flight = flights[i]!;
        const st = stateAt(flight, elapsed, flightMotion);
        const s = stars[i];
        if (!s) continue;
        let { a, x, y } = st;
        if (flight.sky) {
          a *= starFade * (reduced ? 1 : 0.75 + 0.25 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle));
        } else if (!reduced) {
          x += 0.5 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle);
          y += 0.5 * Math.cos(time * ((Math.PI * 2) / (s.period * 1.3)) + s.twinkle);
        }
        if (a < 0.01) continue;
        g.globalAlpha = Math.min(1, a);
        g.fillStyle = `rgb(${st.c[0] | 0} ${st.c[1] | 0} ${st.c[2] | 0})`;
        g.beginPath();
        g.arc(x, y, Math.max(0.3, st.r), 0, Math.PI * 2);
        g.fill();
      }
      frame = requestAnimationFrame(draw);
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
    start();
    addEventListener("resize", onResize);
    document.addEventListener("visibilitychange", start);
    return () => {
      cancelAnimationFrame(frame);
      removeEventListener("resize", onResize);
      document.removeEventListener("visibilitychange", start);
    };
  });
</script>

<canvas bind:this={canvas} class="pointer-events-none fixed inset-0 z-[1] size-full" aria-hidden="true"></canvas>
