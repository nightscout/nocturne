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
  import { DotBatches, RESTING_FRAME_MS, restingColours, rgbText, settleAt } from "./dot-batch.js";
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

  /** The current entry's registration. Another slide's coming or going leaves it as it is. */
  const current = $derived(slide ? registry.for(slide) : undefined);

  let flights: Flight[] = [];
  let startedAt = 0;
  let restsAt = 0;
  let resting = restingColours([]);
  let flightMotion: Motion = "fly";
  let paints: Partial<Record<Paint, Rgb>> = {};
  /** Starts the draw loop again after it stopped at rest. */
  let wake = () => {};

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
    restsAt = now + settleAt(next, motion);
    resting = restingColours(next);
    flightMotion = motion;
    wake();
  }

  // A new registration for the entry, or the sky's light, sends the dots off again once the
  // entry's box is laid out and the fonts a digits formation measures have loaded.
  $effect(() => {
    void current;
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

    /** Where and how bright a dot is drawn this frame; one object, reused for every dot. */
    const at = { a: 0, x: 0, y: 0 };
    const breathe = (i: number, flight: Flight, time: number, st: DotState) => {
      const s = stars[i]!;
      at.a = st.a;
      at.x = st.x;
      at.y = st.y;
      if (flight.sky) {
        at.a *= starFade * (reduced ? 1 : 0.75 + 0.25 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle));
      } else if (!reduced) {
        at.x += 0.5 * Math.sin(time * ((Math.PI * 2) / s.period) + s.twinkle);
        at.y += 0.5 * Math.cos(time * ((Math.PI * 2) / (s.period * 1.3)) + s.twinkle);
      }
      at.a = Math.min(1, at.a);
      return at;
    };

    const drawFlying = (time: number, elapsed: number) => {
      for (let i = 0; i < flights.length; i++) {
        if (!stars[i]) continue;
        const flight = flights[i]!;
        const st = stateAt(flight, elapsed, flightMotion);
        const { a, x, y } = breathe(i, flight, time, st);
        if (a < 0.01) continue;
        g.globalAlpha = a;
        g.fillStyle = rgbText(st.c);
        g.beginPath();
        g.arc(x, y, Math.max(0.3, st.r), 0, Math.PI * 2);
        g.fill();
      }
    };

    const batches = new DotBatches();
    const drawResting = (time: number) => {
      batches.reset(resting.colours.length);
      for (let i = 0; i < flights.length; i++) {
        if (!stars[i]) continue;
        const flight = flights[i]!;
        const { a, x, y } = breathe(i, flight, time, flight.to);
        batches.add(resting.index[i] ?? 0, a, x, y, Math.max(0.3, flight.to.r));
      }
      batches.forEach((colour, alpha, xyr) => {
        g.globalAlpha = alpha;
        g.fillStyle = resting.colours[colour]!;
        g.beginPath();
        for (let k = 0; k < xyr.length; k += 3) {
          const x = xyr[k]!;
          const y = xyr[k + 1]!;
          const r = xyr[k + 2]!;
          g.moveTo(x + r, y);
          g.arc(x, y, r, 0, Math.PI * 2);
        }
        g.fill();
      });
    };

    let drawnAt = -Infinity;
    const draw = (now: number) => {
      frame = 0;
      const atRest = now >= restsAt;
      if (atRest && !reduced && now - drawnAt < RESTING_FRAME_MS) {
        frame = requestAnimationFrame(draw);
        return;
      }
      drawnAt = now;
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

<canvas bind:this={canvas} class="pointer-events-none fixed inset-0 z-[1] size-full" aria-hidden="true"></canvas>
