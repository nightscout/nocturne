import type { ArtworkAutoplay, ArtworkOptions, CropWindow, DetailLevel, LiveClock, Surface, TimedOp } from '../types';
import { BAKED_DETAIL, DEFAULT_DURATION_MS, DEFAULT_TAIL, detailForEdge } from '../types';
import { type AssetKey, type AssetOptions, type AssetVariant, assetAvailable, assetOfOtherPalette, assetUrl, iconAssetKey, loadManifest } from './assets';
import { bakedServesEdge, type BakedManifest, type StripBitmap, drawStill, drawStripFrame, parseBakedManifest, sharedStill, sharedStrip } from './baked';
import { type Capabilities, detectCapabilities } from './capabilities';
import { type EngineHost, type EngineLease, type WasmInstance, getEngineHost } from './engine-host';
import { WatercolourError, toWatercolourError } from './errors';
import { type ModeInputs, type ResolvedMode, fallbackOrder, resolveMode, resolveMotion } from './mode';
import { defaultPaletteFor, sourcePalette } from './palette-defaults';
import { getPresentation } from './presentation';
import { type ArtworkRef, type IconRef, type InstanceArgs, type SceneSource, authoredSceneJson, createRefInstance, iconSvg, isArtworkRef, isIconRef, parseSceneDocument } from './scenes';
import { type Scheduler, type SchedulerHandle, getScheduler } from './scheduler';
import { type ViewportWait, waitNearViewport } from './viewport';

/** `ready` fires again when a still-first player goes live (see `PlayerOptions.stillUntilReady`). */
export type PlayerEvent = 'ready' | 'finished' | 'fallback' | 'error' | 'statechange';

declare global {
  interface Window {
    /** DEV only: live wasm instances keyed by canvas, for the browser audit. */
    __watercolourLive?: Array<{ canvas: HTMLCanvasElement; instance: WasmInstance }>;
  }
}

export interface PlayerState {
  mode: 'pending' | ResolvedMode;
  motion: 'full' | 'reduced';
  playing: boolean;
  finished: boolean;
  /** The latest `seekTo` target has not yet been presented; always false for a static player. */
  seeking: boolean;
  /** Raw wall-clock fraction: linear elapsed, or the engine's own curve. */
  progress: number;
  /** The value fed to the simulation: the caller easing applied to `progress`. */
  easedProgress: number;
  error?: WatercolourError;
  /** Set when a backend failed and a lower one took over. */
  fallbackReason?: string;
  /** Live only: the detail tier and sim grid the loaded scene resolved to. */
  detail?: DetailLevel;
  simResolution?: number;
  /** Live only: simulation steps the loaded scene's timeline runs. */
  totalTicks?: number;
  /** Live only: the engine was released; the canvas holds its last frame and cannot redraw. */
  released?: boolean;
}

/**
 * Runs after a live or baked frame is presented, with that frame's progress
 * and `seeking`: whether the latest `seekTo` target is still to be presented.
 */
export type PlayerProgressCallback = (progress: number, seeking: boolean) => void;

export interface FallbackDetail {
  from: ResolvedMode;
  error: WatercolourError;
}

export interface PlayerOptions extends ArtworkOptions, AssetOptions {
  crop?: CropWindow;
  surface?: Surface;
  /** Overrides the detail tier derived from the artwork reference (live). */
  detail?: DetailLevel;
  /** Live only: overrides the simulation grid side; 0 keeps the detail's default. */
  simResolution?: number;
  /**
   * Live only: while playing, presents the last two simulated ticks blended
   * at the clock's position between them, half a tick behind. For a scene
   * whose growth shows each tick as a step, such as `bloomScene`.
   */
  blendTicks?: boolean;
  /** CSS size and device pixel ratio at creation; defaults to the canvas's current size. */
  width?: number;
  height?: number;
  dpr?: number;
  /**
   * For live mode: once the reveal has finished and its frame is presented,
   * dispose the engine instance while keeping the canvas pixels, so the
   * artwork holds no live slot and no checkpoints afterwards. Under reduced
   * motion, or with `autoplay: 'never'`, it finishes on first appearance and
   * releases after one frame: stills that are numerous (avatars), and one-shot
   * accents that would otherwise pin a slot for as long as they are mounted.
   */
  releaseAfterFinish?: boolean;
  /**
   * Under the `still` presentation, a source with no still asset or strip (a
   * generated scene) renders its finished frame live, booting the engine for
   * it. `false` settles on `none` instead, for a scene that is decoration.
   * Default true.
   */
  liveStill?: boolean;
  /**
   * With `mode: 'auto'`, draws the still instead of booting the engine when
   * the engine host is not ready (no device yet, or one being built) and a
   * still exists: the boot stalls frame presentation for most of a second.
   * A player created once the host is ready runs live. Default true. A still
   * of another palette than the one asked for counts only where live is
   * unavailable; a driven player then boots the engine and starts finished.
   *
   * A player that does not release after finishing is one its host drives
   * (`seek`, `play`, `paint`), which a still cannot follow. Once the host is
   * ready it goes live without a visible change: a live instance painted on
   * the still's seed and detail settles to the finished frame on a hidden
   * canvas, on screen or off, and replaces the still once that frame is
   * presented. It stays the still where live would not be chosen (reduced
   * motion, no GPU, the instance cap), fails, or never presents. A seed or
   * intensity of its own has no still to match, so such a player is not
   * still-first; one that releases after finishing is, and keeps the still,
   * whose seed differs.
   */
  stillUntilReady?: boolean;
  /**
   * The finished still is already on screen beneath the canvas, as an element
   * the caller rendered (the components' server-rendered `<img>`); see
   * {@link PaintedStill}.
   */
  paintedStill?: PaintedStill;
  /** Skips the reveal: finishes on first appearance whatever the motion, as a repaint of a finished artwork does. */
  startFinished?: boolean;
  /**
   * Live only: GPU memory this instance may spend on seek checkpoints.
   * Absent keeps the engine's default, or none past tick 0 for a
   * `releaseAfterFinish` player, which nothing can seek once it has let go;
   * 0 leaves it with no checkpoint, so a backwards seek
   * replays from the start instead of restoring a nearer state.
   */
  checkpointBudgetBytes?: number;
  scheduler?: Scheduler;
  engineHost?: EngineHost;
  capabilities?: () => Promise<Capabilities>;
  onProgress?: PlayerProgressCallback;
}

/**
 * A finished still the caller has already put on screen beneath the canvas,
 * which the player takes as its static rung instead of drawing one.
 *
 * Where the player would draw the still (the `still` presentation,
 * `mode: 'static'`, or still-first), it draws nothing: no asset lookup, no
 * fetch, no decode and no canvas context, and its state reads `static` and
 * finished. With `mode: 'auto'` it is still-first whether or not the engine
 * host is ready, since a reveal would have to blank a picture already shown
 * (one of another palette than the one asked for gives way to the finished
 * live frame instead);
 * a player its host drives goes live on the finished frame as
 * `stillUntilReady` describes. `release` is called once, in the task that
 * puts a frame of the canvas's own on screen, and the caller hides the
 * element in it, so the two never show together.
 */
export interface PaintedStill {
  /**
   * `still`: the artwork's baked final, which a live frame on the same seed
   * can replace. `glyph`: the plain Lucide SVG of an icon with no baked
   * final, which nothing replaces, as the canvas-drawn glyph is not.
   */
  kind: 'still' | 'glyph';
  release(): void;
}

export interface ArtworkPlayer {
  play(): void;
  pause(): void;
  /** Back to the blank sheet, paused. */
  reset(): void;
  /** Artistic progress 0..1; pauses. */
  seek(progress: number): void;
  /** Latest target wins; live replay is spread over admitted display frames. */
  seekTo(progress: number): void;
  finishImmediately(): void;
  /**
   * Live mode only: carries the artwork on as a live session that `clock`
   * runs, and queues `ops` in it after everything painted before. A reveal
   * still running is finished first, a budgeted slice per frame. The session
   * plays until `clock.idleTicks` after its last operation, dries and stops;
   * the next `paint` starts it again. It only moves forward: once live, seek
   * and reset are ignored, and the instance is kept through every stop. A
   * `releaseAfterFinish` player that let go before its first paint has
   * nothing left to paint on. Other modes ignore it.
   */
  paint(ops: readonly TimedOp[], clock: LiveClock): void;
  resize(width: number, height: number, dpr?: number): void;
  dispose(): void;
  on(event: 'fallback', listener: (detail: FallbackDetail) => void): () => void;
  on(event: 'error', listener: (error: WatercolourError) => void): () => void;
  on(event: 'ready' | 'finished' | 'statechange', listener: () => void): () => void;
  readonly state: PlayerState;
  /** Resolves once a backend is drawing (or the player settled on `none`). */
  readonly ready: Promise<void>;
  /** The element being drawn to; differs from the one passed in only after a live-to-baked fallback. */
  readonly canvas: HTMLCanvasElement;
  /** Live mode only: PNG of the current state at `width` x `height`. */
  exportPng(width: number, height: number): Promise<Uint8Array>;
  /** Live mode only: the baked strip and its manifest; leaves the playback finished. */
  exportStrip(frames: number, size: number): Promise<{ strip: Uint8Array; manifest: BakedManifest }>;
}

interface BackendCallbacks {
  onFinished(): void;
  onFault(error: WatercolourError): void;
  onProgress?: PlayerProgressCallback;
  /** Live only: a frame was counted as drawn without being presented (see {@link MAX_UNPRESENTED_RENDERS}). */
  onUnpresented?(): void;
}

interface PixelSize {
  width: number;
  height: number;
}

function sourceEdge(size: PixelSize, crop?: CropWindow): number {
  return Math.max(size.width / (crop?.width ?? 1), size.height / (crop?.height ?? 1));
}

interface Backend {
  readonly mode: ResolvedMode;
  readonly canvas: HTMLCanvasElement;
  readonly playing: boolean;
  readonly finished: boolean;
  readonly seeking: boolean;
  readonly progress: number;
  /** The eased value fed to the simulation; `progress` is the raw wall fraction. */
  readonly easedProgress: number;
  readonly detail?: DetailLevel;
  readonly simResolution?: number;
  readonly totalTicks?: number;
  readonly isReleased?: boolean;
  play(): void;
  pause(): void;
  reset(): void;
  seek(progress: number): void;
  seekTo(progress: number): void;
  /** `sliced`: run the rest of the reveal over the coming frames rather than in this call. */
  finish(sliced?: boolean): void;
  paint?(ops: readonly TimedOp[], clock: LiveClock): void;
  resize(size: PixelSize): void;
  dispose(): void;
  exportPng?(width: number, height: number): Promise<Uint8Array>;
  exportStrip?(frames: number, size: number): Promise<Uint8Array>;
}

function pixelSize(width: number, height: number, dpr: number): PixelSize {
  const ratio = Math.min(2, Math.max(0.5, Number.isFinite(dpr) && dpr > 0 ? dpr : 1));
  return {
    width: Math.max(1, Math.round(width * ratio)),
    height: Math.max(1, Math.round(height * ratio)),
  };
}

/** DEV only: drops a freed instance from the audit list, which otherwise holds every instance the page ever made. */
function forgetLive(instance: WasmInstance): void {
  if (!import.meta.env.DEV || typeof window === 'undefined' || !window.__watercolourLive) return;
  window.__watercolourLive = window.__watercolourLive.filter((entry) => entry.instance !== instance);
}

/**
 * The budget handed to the engine. The engine reads 0 as "its default", so
 * the documented 0 goes over as one byte, which is below any checkpoint and
 * leaves the instance none.
 */
export function checkpointBudget(options: Pick<PlayerOptions, 'checkpointBudgetBytes' | 'releaseAfterFinish'>): number | undefined {
  const bytes = options.checkpointBudgetBytes ?? (options.releaseAfterFinish ? 0 : undefined);
  return bytes === 0 ? 1 : bytes;
}

/**
 * The swap between context types is one-way: a canvas that has handed out a
 * WebGPU context can never give a 2D one, and a 2D-locked canvas can never
 * give a WebGPU one. A backend that needs the other context therefore
 * replaces the element in place. `twoDUsed` records which canvases hold a 2D
 * context so a live backend knows to swap in a fresh element before attach.
 */
const twoDUsed = new WeakSet<HTMLCanvasElement>();

function acquire2d(canvas: HTMLCanvasElement): { canvas: HTMLCanvasElement; ctx: CanvasRenderingContext2D } {
  const ctx = canvas.getContext('2d');
  if (ctx) {
    twoDUsed.add(canvas);
    return { canvas, ctx };
  }
  const fresh = canvas.cloneNode(false) as HTMLCanvasElement;
  canvas.replaceWith(fresh);
  const freshCtx = fresh.getContext('2d');
  if (!freshCtx) throw new WatercolourError('Engine', 'no 2D canvas context available');
  twoDUsed.add(fresh);
  return { canvas: fresh, ctx: freshCtx };
}

/** The element for a WebGPU swapchain, replacing a 2D-locked one in place. */
function acquireWebgpu(canvas: HTMLCanvasElement): HTMLCanvasElement {
  if (!twoDUsed.has(canvas)) return canvas;
  const fresh = canvas.cloneNode(false) as HTMLCanvasElement;
  canvas.replaceWith(fresh);
  return fresh;
}

/** Numeric inverse of a monotonic easing, for seek-to-artistic-progress. */
export function invertEasing(easing: (t: number) => number, y: number): number {
  if (y <= 0) return 0;
  if (y >= 1) return 1;
  let lo = 0;
  let hi = 1;
  for (let i = 0; i < 24; i++) {
    const mid = (lo + hi) / 2;
    if (easing(mid) < y) lo = mid;
    else hi = mid;
  }
  return (lo + hi) / 2;
}

/**
 * Presents in a row that may find no swapchain texture before a frame counts
 * as drawn anyway. A still holds the one still turn until it presents, so a
 * canvas that never gets a texture would otherwise block every still after it.
 */
export const MAX_UNPRESENTED_RENDERS = 30;

class LiveBackend implements Backend {
  readonly mode = 'live' as const;
  private dirty = true;
  /**
   * The next frame shades the simulation: a tick ran or the frame was
   * invalidated. Otherwise a `blendTicks` frame only blends the images
   * already shaded, a cost `gpuRenderMs` does not measure.
   */
  private reshade = true;
  private unpresented = 0;
  private isPlaying = false;
  /** Running to the end a slice per frame; nothing is presented until it gets there. */
  private settling = false;
  private seekTick: number | undefined;
  private playAfterSeek = false;
  private seekPresentPending = false;
  private handle: SchedulerHandle;
  private disposed = false;
  private released = false;
  /** Carried on as a live session by `paint`: its clock runs the ticks, not the reveal's easing. */
  private live = false;
  /** Painted while the reveal is still finishing. */
  private queued: { ops: readonly TimedOp[]; clock: LiveClock }[] = [];
  private readonly releaseAfterFinish: boolean;
  private readonly unsubscribeLost: () => void;
  private readonly easing?: (t: number) => number;
  private readonly resolvedDetail: DetailLevel;
  private readonly durationMs: number;
  private readonly scheduler: Scheduler;
  /** Wall-clock progress holder while `easing` drives `advanceToProgress`. */
  private elapsedMs = 0;

  static async create(
    canvas: HTMLCanvasElement,
    source: SceneSource,
    durationMs: number,
    size: PixelSize,
    host: EngineHost,
    scheduler: Scheduler,
    callbacks: BackendCallbacks,
    options: PlayerOptions,
    signal: AbortSignal,
    endTurn?: () => void,
    unobserved = endTurn !== undefined,
  ): Promise<LiveBackend> {
    try {
      const lease = await host.acquire();
      signal.throwIfAborted();
      // Live reveals pick the detail tier from the canvas's BACKING long edge
      // (the size passed in is DPR-scaled). The simulation grid is the tier's
      // own, whatever the canvas: the fluid moves in cells, so a different
      // grid paints a different picture, and one tier must paint the same one
      // at every size. An explicit `detail`/`simResolution` option wins.
      const longEdge = sourceEdge(size, options.crop);
      const resolvedDetail = options.detail ?? detailForEdge(longEdge);
      // Catalogue scenes carry their own tick tail; only the wall-clock split
      // is passed through, so `tail` is the share of the duration the paint
      // phase does NOT get.
      const instanceArgs: InstanceArgs = [durationMs, 0, 1 - (options.tail ?? DEFAULT_TAIL), checkpointBudget(options)];
      let instance: WasmInstance;
      if (isArtworkRef(source) || isIconRef(source)) {
        instance = createRefInstance(lease.engine, lease.module, source, { detail: resolvedDetail, simResolution: options.simResolution }, instanceArgs);
      } else {
        const sceneJson = authoredSceneJson(source, lease.module);
        // A caller's document gets the typed version error; the engine's own
        // are written at the version it reads.
        parseSceneDocument(sceneJson);
        instance = lease.engine.createInstance(sceneJson, ...instanceArgs);
      }
      if (options.easing) instance.setProgressCurve('linear');
      try {
        if (options.crop) {
          const { x, y, width, height } = options.crop;
          instance.setCrop(x, y, width, height);
        }
        if (options.blendTicks) instance.enableTickBlending();
        const target = acquireWebgpu(canvas);
        instance.attach(target, size.width, size.height);
        if (import.meta.env.DEV) (window.__watercolourLive ??= []).push({ canvas: target, instance });
        return new LiveBackend(
          target,
          instance,
          lease,
          host,
          scheduler,
          callbacks,
          options.releaseAfterFinish ?? false,
          options.easing,
          resolvedDetail,
          durationMs,
          endTurn,
          unobserved,
        );
      } catch (error) {
        instance.dispose();
        throw error;
      }
    } catch (error) {
      host.release();
      throw toWatercolourError(error);
    }
  }

  private constructor(
    readonly canvas: HTMLCanvasElement,
    private readonly instance: WasmInstance,
    private readonly lease: EngineLease,
    private readonly host: EngineHost,
    scheduler: Scheduler,
    private readonly callbacks: BackendCallbacks,
    releaseAfterFinish: boolean,
    easing: ((t: number) => number) | undefined,
    resolvedDetail: DetailLevel,
    durationMs: number,
    /**
     * Set for a still: ends its live turn once the instance is freed. A still
     * is ticked on screen or off, because the turn it holds blocks every
     * later still; it waited to be near the viewport before taking one.
     */
    private readonly endTurn: (() => void) | undefined,
    /** Ticked on screen or off until {@link observe}. */
    unobserved: boolean,
  ) {
    this.releaseAfterFinish = releaseAfterFinish;
    this.easing = easing;
    this.resolvedDetail = resolvedDetail;
    this.durationMs = durationMs;
    this.scheduler = scheduler;
    this.handle = this.register(unobserved ? null : canvas);
    this.unsubscribeLost = host.onLost((message) => this.fault(new WatercolourError('DeviceLost', message)));
    this.handle.setActive(true);
  }

  /** Skips frames while the canvas is out of view, for a backend created unobserved. */
  observe(): void {
    if (this.disposed || this.released) return;
    const active = this.handle.active;
    this.handle.dispose();
    this.handle = this.register(this.canvas);
    this.handle.setActive(active);
  }

  private register(element: HTMLCanvasElement | null): SchedulerHandle {
    return this.scheduler.register({
      element,
      tick: (dt) => this.tick(dt),
      render: () => this.render(),
      gpuCostMs: (elapsedSeconds) => this.gpuCostMs(elapsedSeconds),
    });
  }

  get seeking(): boolean {
    return this.seekPresentPending;
  }

  get playing(): boolean {
    return this.isPlaying;
  }

  get finished(): boolean {
    if (this.released) return true;
    return this.guarded(() => this.instance.isFinished(), false);
  }

  get progress(): number {
    if (this.released) return 1;
    if (this.easing && !this.live) return Math.min(1, this.elapsedMs / this.durationMs);
    return this.guarded(() => this.instance.progress(), 0);
  }

  get easedProgress(): number {
    if (this.released) return 1;
    if (this.easing && !this.live) return this.easing(Math.min(1, this.elapsedMs / this.durationMs));
    return this.guarded(() => this.instance.progress(), 0);
  }

  get detail(): DetailLevel {
    return this.resolvedDetail;
  }

  get simResolution(): number | undefined {
    if (this.released) return undefined;
    return this.guarded(() => this.instance.simResolution(), undefined);
  }

  get isReleased(): boolean {
    return this.released;
  }

  get totalTicks(): number | undefined {
    if (this.released) return undefined;
    return this.guarded(() => this.instance.totalTicks(), undefined);
  }

  play(): void {
    if (this.disposed || this.released || this.settling) return;
    if (this.seekPresentPending) {
      this.playAfterSeek = true;
      return;
    }
    if (this.finished) return;
    this.instance.play();
    this.isPlaying = true;
    this.handle.setActive(true);
  }

  pause(): void {
    if (this.disposed || this.released) return;
    this.playAfterSeek = false;
    this.instance.pause();
    this.isPlaying = false;
  }

  reset(): void {
    if (this.live) return;
    this.queued = [];
    this.seekTick = undefined;
    this.seekPresentPending = false;
    this.playAfterSeek = false;
    this.settling = false;
    if (this.easing) this.elapsedMs = 0;
    this.step(() => this.instance.reset());
    this.isPlaying = false;
  }

  seek(progress: number): void {
    if (this.live) return;
    this.seekTick = undefined;
    this.seekPresentPending = false;
    this.playAfterSeek = false;
    this.settling = false;
    const p = Math.min(1, Math.max(0, progress));
    if (this.easing) {
      // `seek` takes the artistic (eased) progress the caller sees, so drive
      // the engine to `p` directly and park the wall clock at its inverse.
      this.elapsedMs = invertEasing(this.easing, p) * this.durationMs;
      this.step(() => this.instance.seekProgress(p));
    } else {
      this.step(() => this.instance.seekProgress(p));
    }
    this.isPlaying = this.guarded(() => this.instance.isPlaying(), false);
  }

  seekTo(progress: number): void {
    if (this.disposed || this.released || this.live) return;
    this.seekTick = this.instance.tickForProgress(Math.min(1, Math.max(0, progress)));
    this.seekPresentPending = true;
    this.playAfterSeek = false;
    this.isPlaying = false;
    this.settling = false;
    this.handle.setActive(true);
  }

  finish(sliced = false): void {
    if (this.disposed || this.released) return;
    // Finishing outright finishes what was painted too; a sliced finish goes live once its slices are done.
    if (!sliced) this.flushPaints();
    this.seekTick = undefined;
    this.seekPresentPending = false;
    this.playAfterSeek = false;
    if (this.easing) this.elapsedMs = this.durationMs;
    this.isPlaying = false;
    if (sliced && this.instance.advanceTicks) {
      this.instance.pause();
      this.settling = true;
      this.handle.setActive(true);
      this.settle(false);
      return;
    }
    this.settling = false;
    this.step(() => this.instance.finishImmediately());
    this.callbacks.onFinished();
    this.flushPaints();
    // Presented now rather than on the scheduler's next visible frame, so a
    // host finishing an off-screen still does not leave it holding its slot.
    if (this.releaseAfterFinish) this.render();
  }

  paint(ops: readonly TimedOp[], clock: LiveClock): void {
    if (this.disposed || this.released) return;
    this.queued.push({ ops, clock });
    if (this.live || this.finished) {
      this.flushPaints();
      return;
    }
    if (!this.settling) this.finish(true);
  }

  /** Appends what was painted, going live first; the reveal must have finished or be finishable at once. */
  private flushPaints(): void {
    const queued = this.queued.splice(0);
    if (queued.length === 0) return;
    this.seekTick = undefined;
    this.seekPresentPending = false;
    this.playAfterSeek = false;
    this.settling = false;
    this.step(() => {
      if (!this.live) {
        const { ticksPerSecond, idleTicks } = queued[0]!.clock;
        this.instance.goLive(ticksPerSecond, idleTicks);
        this.live = true;
      }
      for (const { ops } of queued) {
        this.instance.appendOperations(JSON.stringify(ops.map(({ afterTicks, op }) => ({ after_ticks: afterTicks, op }))));
      }
    });
    if (this.disposed || this.released || !this.live) return;
    this.isPlaying = true;
    this.handle.setActive(true);
  }

  resize(size: PixelSize): void {
    this.step(() => this.instance.resize(size.width, size.height));
  }

  async exportPng(width: number, height: number): Promise<Uint8Array> {
    this.ensureAlive();
    try {
      return await this.instance.exportPng(width, height);
    } catch (error) {
      throw toWatercolourError(error);
    }
  }

  async exportStrip(frames: number, size: number): Promise<Uint8Array> {
    this.ensureAlive();
    try {
      const strip = await this.instance.exportStrip(frames, size);
      this.isPlaying = false;
      this.dirty = true;
      this.reshade = true;
      this.handle.setActive(true);
      return strip;
    } catch (error) {
      throw toWatercolourError(error);
    }
  }

  exportManifest(frames: number, size: number, durationMs: number): BakedManifest {
    return parseBakedManifest(this.lease.module.bakedManifest(frames, size, size, durationMs));
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    if (!this.released) {
      this.unsubscribeLost();
      this.handle.dispose();
      forgetLive(this.instance);
      try {
        this.instance.dispose();
      } catch {
        // Already freed by a device loss; nothing left to release.
      }
      this.host.release();
      this.endTurn?.();
    }
  }

  private tick(dt: number): void {
    if (this.seekTick !== undefined) {
      const target = this.seekTick;
      const remaining = this.scheduler.budgetRemainingMs();
      const gpuTickMs = this.host.stats()?.gpuTickMs;
      const ticks = Math.max(1, this.scheduler.slices.next(remaining, this.scheduler.gpuBudgetRemainingMs(), gpuTickMs));
      const started = this.scheduler.now();
      let replayed = 0;
      this.step(() => { replayed = this.instance.seekTowardsTick(target, ticks); });
      if (this.disposed || this.released) return;
      this.scheduler.slices.record(replayed, this.scheduler.now() - started);
      this.scheduler.chargeGpuMs(replayed * (gpuTickMs ?? 0));
      if (this.easing) this.elapsedMs = invertEasing(this.easing, this.instance.progress()) * this.durationMs;
      if (this.instance.currentTick() === target) this.seekTick = undefined;
      return;
    }
    if (this.settling) {
      this.settle(true);
      return;
    }
    if (!this.isPlaying || this.disposed || this.released) return;
    this.step(() => {
      const before = this.instance.currentTick();
      let changed: boolean | void;
      if (this.easing && !this.live) {
        this.elapsedMs = Math.min(this.durationMs, this.elapsedMs + dt * 1000);
        changed = this.instance.advanceToProgress(this.easing(this.elapsedMs / this.durationMs));
      } else {
        changed = this.instance.advanceByElapsed(dt);
      }
      const ticked = this.instance.currentTick() - before;
      this.scheduler.chargeGpuMs(ticked * (this.host.stats()?.gpuTickMs ?? 0));
      if (ticked > 0) this.reshade = true;
      return changed;
    }, false);
  }

  /**
   * The GPU time this frame's tick and render are expected to take. A seek or
   * settle slice sizes itself to the GPU budget left, so only its first tick
   * is reserved. A render is reserved, and charged, only when it reshades.
   */
  private gpuCostMs(elapsedSeconds: number): number {
    const stats = this.host.stats();
    const ticks = this.seekTick !== undefined || this.settling ? 1 : this.isPlaying ? this.ticksDue(elapsedSeconds) : 0;
    const renders = !this.settling && (ticks > 0 || this.reshade);
    return ticks * (stats?.gpuTickMs ?? 0) + (renders ? (stats?.gpuRenderMs ?? 0) : 0);
  }

  private ticksDue(elapsedSeconds: number): number {
    if (!this.easing || this.live) return this.instance.ticksDue(elapsedSeconds);
    const elapsedMs = Math.min(this.durationMs, this.elapsedMs + elapsedSeconds * 1000);
    return this.instance.ticksDueAtProgress(this.easing(elapsedMs / this.durationMs));
  }

  /**
   * The steps `finishImmediately` takes, in calls `Scheduler.slices` sizes to
   * what the scheduler's frame budget has left. A still's whole run in one
   * task is tens of milliseconds on a desktop GPU and several times that on a
   * phone.
   *
   * Outside the frame callback it runs only on budget the frame left over: a
   * still handed its turn there starts at once rather than a frame later. In
   * the frame it runs at least one call, so work that took the whole budget
   * before it does not stall it.
   */
  private settle(inFrame: boolean): void {
    const { scheduler } = this;
    const gpuTickMs = this.host.stats()?.gpuTickMs;
    let done = false;
    this.step(() => {
      let ran = false;
      while (!done) {
        const remaining = scheduler.budgetRemainingMs();
        let ticks = remaining > 0 ? scheduler.slices.next(remaining, scheduler.gpuBudgetRemainingMs(), gpuTickMs) : 0;
        if (ticks === 0) {
          if (ran || !inFrame) break;
          ticks = 1;
        }
        const started = scheduler.now();
        done = this.instance.advanceTicks!(ticks);
        scheduler.slices.record(ticks, scheduler.now() - started);
        scheduler.chargeGpuMs(ticks * (gpuTickMs ?? 0));
        ran = true;
      }
      return ran;
    });
    if (!done || !this.settling) return;
    this.settling = false;
    this.callbacks.onFinished();
    this.flushPaints();
    if (!inFrame) this.render();
  }

  private render(): void {
    if (this.disposed || this.released || this.settling) return;
    if (this.dirty) {
      let presented: boolean | void;
      try {
        presented = this.instance.render();
        if (this.reshade) this.scheduler.chargeGpuMs(this.host.stats()?.gpuRenderMs ?? 0);
      } catch (error) {
        this.fault(toWatercolourError(error));
        return;
      }
      // No swapchain texture this frame; a still released now would keep a blank canvas.
      if (presented === false && (this.seekPresentPending || ++this.unpresented < MAX_UNPRESENTED_RENDERS)) return;
      this.unpresented = 0;
      this.dirty = false;
      this.reshade = false;
      const seekPresented = this.seekPresentPending && this.seekTick === undefined;
      if (seekPresented) this.seekPresentPending = false;
      if (presented !== false) this.callbacks.onProgress?.(this.progress, this.seekPresentPending);
      else this.callbacks.onUnpresented?.();
      if (this.disposed || this.released) return;
      if (seekPresented && this.playAfterSeek) {
        this.playAfterSeek = false;
        this.play();
      }
      if (this.isPlaying && this.instance.isFinished()) {
        this.isPlaying = false;
        this.callbacks.onFinished();
      }
      if (this.releaseAfterFinish && !this.live && this.guarded(() => this.instance.isFinished(), true)) {
        // The canvas keeps the presented frame; free the slot and checkpoints.
        this.releaseResources();
        return;
      }
    }
    if (!this.isPlaying && this.seekTick === undefined && !this.dirty && !this.released) this.handle.setActive(false);
  }

  private releaseResources(): void {
    if (this.released || this.disposed) return;
    this.released = true;
    this.unsubscribeLost();
    this.handle.dispose();
    forgetLive(this.instance);
    try {
      this.instance.dispose();
    } catch {
      // Already freed by a device loss; nothing left to release.
    }
    this.host.release();
    this.endTurn?.();
  }

  /**
   * `action` returns `false` when it left the simulation as it was, which
   * needs no new frame. `reshades` false leaves `reshade` to the action.
   */
  private step(action: () => boolean | void, reshades = true): void {
    if (this.disposed || this.released) return;
    try {
      if (action() === false) return;
      this.dirty = true;
      if (reshades) this.reshade = true;
      this.handle.setActive(true);
    } catch (error) {
      this.fault(toWatercolourError(error));
    }
  }

  private guarded<T>(read: () => T, fallback: T): T {
    if (this.disposed) return fallback;
    try {
      return read();
    } catch {
      return fallback;
    }
  }

  private ensureAlive(): void {
    if (this.disposed || this.released) throw new WatercolourError('Disposed', 'player disposed');
  }

  private fault(error: WatercolourError): void {
    if (this.disposed || this.released) return;
    this.isPlaying = false;
    this.settling = false;
    this.callbacks.onFault(error);
  }
}

class BakedBackend implements Backend {
  readonly mode = 'baked' as const;
  private elapsedMs = 0;
  private isPlaying = false;
  private dirty = true;
  private seekPending = false;
  private size: PixelSize;
  private readonly handle: SchedulerHandle;
  private disposed = false;
  private readonly easing?: (t: number) => number;
  private readonly durationMs: number;

  static async create(
    canvas: HTMLCanvasElement,
    urls: { manifest: string; strip: string },
    durationMs: number,
    size: PixelSize,
    scheduler: Scheduler,
    callbacks: BackendCallbacks,
    options: PlayerOptions,
  ): Promise<BakedBackend> {
    const manifest = await loadManifest(urls.manifest);
    const strip = await sharedStrip(urls.strip, manifest);
    const target = acquire2d(canvas);
    return new BakedBackend(target.canvas, target.ctx, strip, durationMs, size, scheduler, callbacks, options.easing, options.crop);
  }

  private constructor(
    readonly canvas: HTMLCanvasElement,
    private readonly ctx: CanvasRenderingContext2D,
    private readonly strip: StripBitmap,
    durationMs: number,
    size: PixelSize,
    scheduler: Scheduler,
    private readonly callbacks: BackendCallbacks,
    easing: ((t: number) => number) | undefined,
    private readonly crop?: CropWindow,
  ) {
    this.durationMs = durationMs;
    this.easing = easing;
    this.size = size;
    this.applySize();
    this.handle = scheduler.register({
      element: canvas,
      tick: (dt) => this.tick(dt),
      render: () => this.render(),
    });
    this.handle.setActive(true);
  }

  get seeking(): boolean {
    return this.seekPending;
  }

  get playing(): boolean {
    return this.isPlaying;
  }

  get progress(): number {
    return Math.min(1, this.elapsedMs / this.durationMs);
  }

  /** The eased value actually drawn from the strip; strips are baked at wall-clock spacing, so no tail-hold. */
  get easedProgress(): number {
    return this.frameProgress();
  }

  get finished(): boolean {
    return this.progress >= 1;
  }

  play(): void {
    if (this.disposed || this.finished) return;
    this.isPlaying = true;
    this.handle.setActive(true);
  }

  pause(): void {
    this.isPlaying = false;
  }

  reset(): void {
    this.elapsedMs = 0;
    this.isPlaying = false;
    this.seekPending = false;
    this.invalidate();
  }

  seek(progress: number): void {
    this.elapsedMs = Math.min(1, Math.max(0, progress)) * this.durationMs;
    this.isPlaying = false;
    this.seekPending = false;
    this.invalidate();
  }

  /** A strip frame is drawn directly; play waits for the target to be drawn, as live does. */
  seekTo(progress: number): void {
    this.seek(progress);
    this.seekPending = true;
  }

  finish(): void {
    this.elapsedMs = this.durationMs;
    this.isPlaying = false;
    this.seekPending = false;
    this.invalidate();
    this.callbacks.onFinished();
  }

  resize(size: PixelSize): void {
    this.size = size;
    this.applySize();
    this.invalidate();
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    // The strip is borrowed from `sharedStrip` and outlives this backend.
    this.handle.dispose();
  }

  private applySize(): void {
    this.canvas.width = this.size.width;
    this.canvas.height = this.size.height;
  }

  private invalidate(): void {
    if (this.disposed) return;
    this.dirty = true;
    this.handle.setActive(true);
  }

  private tick(dt: number): void {
    if (!this.isPlaying || this.seekPending) return;
    this.elapsedMs = Math.min(this.durationMs, this.elapsedMs + dt * 1000);
    this.dirty = true;
  }

  /** Progress fed to the strip: eased, linear over the wall clock. */
  private frameProgress(): number {
    const t = Math.min(1, this.elapsedMs / this.durationMs);
    return this.easing ? this.easing(t) : t;
  }

  private render(): void {
    if (this.disposed) return;
    if (this.dirty) {
      this.dirty = false;
      drawStripFrame(this.ctx, this.strip, this.frameProgress(), this.size.width, this.size.height, this.crop);
      this.seekPending = false;
      this.callbacks.onProgress?.(this.progress, false);
      if (this.disposed) return;
      if (this.isPlaying && this.finished) {
        this.isPlaying = false;
        this.callbacks.onFinished();
      }
    }
    if (!this.isPlaying && !this.dirty) this.handle.setActive(false);
  }
}

/**
 * The long edge, in device pixels, up to which the static rung draws the
 * 128 px final instead of the 512 px one. At or below it the small file is
 * never enlarged, and a 32 px avatar decodes 64 KB of pixels instead of 1 MB.
 */
export const SMALL_STILL_EDGE = 128;

/** Which final a canvas this many device pixels on its long edge draws. */
export function stillVariant(longEdgeDevicePx: number, hasSmall: boolean): 'final' | 'final-small' {
  return hasSmall && longEdgeDevicePx <= SMALL_STILL_EDGE ? 'final-small' : 'final';
}

class StaticBackend implements Backend {
  readonly mode = 'static' as const;
  readonly playing = false;
  readonly seeking = false;
  readonly finished = true;
  readonly progress = 1;
  readonly easedProgress = 1;
  private disposed = false;

  /** `larger` resolves the full-size final, for a small still resized past {@link SMALL_STILL_EDGE}. */
  static async create(
    canvas: HTMLCanvasElement,
    url: string,
    size: PixelSize,
    callbacks: BackendCallbacks,
    larger?: () => Promise<string>,
    crop?: CropWindow,
  ): Promise<StaticBackend> {
    const image = await sharedStill(url);
    const target = acquire2d(canvas);
    const backend = new StaticBackend(target.canvas, target.ctx, image, size, larger, crop);
    queueMicrotask(() => callbacks.onFinished());
    return backend;
  }

  private constructor(
    readonly canvas: HTMLCanvasElement,
    private readonly ctx: CanvasRenderingContext2D,
    private image: ImageBitmap,
    private size: PixelSize,
    private larger: (() => Promise<string>) | undefined,
    private readonly crop?: CropWindow,
  ) {
    this.draw();
  }

  play(): void {}
  pause(): void {}
  reset(): void {}
  seek(): void {}
  seekTo(): void {}
  finish(): void {}

  resize(size: PixelSize): void {
    this.size = size;
    this.draw();
    const larger = this.larger;
    if (!larger || sourceEdge(size, this.crop) <= SMALL_STILL_EDGE) return;
    this.larger = undefined;
    void larger()
      .then(sharedStill)
      .then((image) => {
        this.image = image;
        this.draw();
      })
      .catch(() => {
        // The small still stays up, enlarged; nothing better to draw.
      });
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    // The bitmap is borrowed from `sharedStill` and outlives this backend.
  }

  private draw(): void {
    if (this.disposed) return;
    this.canvas.width = this.size.width;
    this.canvas.height = this.size.height;
    drawStill(this.ctx, this.image, this.size.width, this.size.height, this.crop);
  }
}

/** The static rung of a player whose still the caller already painted: see {@link PaintedStill}. */
class PaintedStillBackend implements Backend {
  readonly mode = 'static' as const;
  readonly playing = false;
  readonly seeking = false;
  readonly finished = true;
  readonly progress = 1;
  readonly easedProgress = 1;

  static create(canvas: HTMLCanvasElement, painted: PaintedStill, callbacks: BackendCallbacks): PaintedStillBackend {
    const backend = new PaintedStillBackend(canvas, painted);
    queueMicrotask(() => callbacks.onFinished());
    return backend;
  }

  private constructor(
    readonly canvas: HTMLCanvasElement,
    readonly painted: PaintedStill,
  ) {}

  play(): void {}
  pause(): void {}
  reset(): void {}
  seek(): void {}
  seekTo(): void {}
  finish(): void {}
  resize(): void {}
  dispose(): void {}
}

/** A still a live frame on the same seed can replace: the drawn final, or a painted one that is not a glyph. */
function upgradableStill(backend: Backend | undefined): backend is StaticBackend | PaintedStillBackend {
  return backend instanceof StaticBackend || (backend instanceof PaintedStillBackend && backend.painted.kind === 'still');
}

/**
 * The plain-Lucide-SVG fallback for icon sources: draws the element list as
 * an inline SVG image when no GPU is available. It always resolves, so an
 * icon never falls to `none`.
 */
class IconSvgBackend implements Backend {
  readonly mode = 'static' as const;
  readonly playing = false;
  readonly seeking = false;
  readonly finished = true;
  readonly progress = 1;
  readonly easedProgress = 1;
  private disposed = false;

  static async create(
    canvas: HTMLCanvasElement,
    ref: IconRef,
    size: PixelSize,
    callbacks: BackendCallbacks,
  ): Promise<IconSvgBackend> {
    const target = acquire2d(canvas);
    const backend = new IconSvgBackend(target.canvas, target.ctx, ref, size);
    await backend.draw();
    if (!backend.disposed) queueMicrotask(() => callbacks.onFinished());
    return backend;
  }

  private constructor(
    readonly canvas: HTMLCanvasElement,
    private readonly ctx: CanvasRenderingContext2D,
    private readonly ref: IconRef,
    private size: PixelSize,
  ) {}

  play(): void {}
  pause(): void {}
  reset(): void {}
  seek(): void {}
  seekTo(): void {}
  finish(): void {}

  resize(size: PixelSize): void {
    this.size = size;
    void this.draw();
  }

  dispose(): void {
    this.disposed = true;
  }

  private async draw(): Promise<void> {
    if (this.disposed) return;
    this.canvas.width = this.size.width;
    this.canvas.height = this.size.height;
    const url = URL.createObjectURL(
      new Blob([iconSvg(this.ref.icon, this.ref.surface ?? 'light')], { type: 'image/svg+xml;charset=utf-8' }),
    );
    try {
      const img = new Image();
      await new Promise<void>((resolve, reject) => {
        img.onload = () => resolve();
        img.onerror = () => reject(new WatercolourError('Engine', 'icon SVG decode failed'));
        img.src = url;
      });
      if (this.disposed) return;
      this.ctx.drawImage(img, 0, 0, this.size.width, this.size.height);
    } finally {
      URL.revokeObjectURL(url);
    }
  }
}

/**
 * The static rung an icon source draws: its baked final when one exists, else
 * the plain-SVG fallback, which always resolves so an icon never falls to
 * `none`. Exported so the two paths are unit-testable without a canvas.
 */
export function iconStaticBackend(icon: IconRef | undefined, hasFinal: boolean): 'baked' | 'svg' {
  return icon && !hasFinal ? 'svg' : 'baked';
}

/**
 * What a player does once its backend is ready. A `releaseAfterFinish` player
 * that autoplays still reveals, and releases when the reveal ends.
 */
export function autoplayAction(
  motion: 'full' | 'reduced',
  autoplay: ArtworkAutoplay | undefined,
  releaseAfterFinish: boolean | undefined,
): 'finish' | 'play' | 'wait' {
  if (motion === 'reduced') return 'finish';
  if ((autoplay ?? 'once') === 'once') return 'play';
  return releaseAfterFinish ? 'finish' : 'wait';
}

type Listener = (payload?: unknown) => void;

type Availability = Pick<ModeInputs, 'hasBaked' | 'hasStatic' | 'stillOfOtherPalette'>;

const ASSET_CASES: readonly Availability[] = [
  { hasBaked: false, hasStatic: false },
  { hasBaked: true, hasStatic: false },
  { hasBaked: false, hasStatic: true },
  { hasBaked: true, hasStatic: true },
];

const NO_GPU: Capabilities = { webgpu: false, adapter: false, reducedMotion: true, offscreenCanvas: false, reason: 'not probed for a still' };

class Player implements ArtworkPlayer {
  private backend: Backend | undefined;
  private disposed = false;
  private size: PixelSize;
  private mode: 'pending' | ResolvedMode = 'pending';
  private motion: 'full' | 'reduced' = 'full';
  private error: WatercolourError | undefined;
  private fallbackReason: string | undefined;
  private currentCanvas: HTMLCanvasElement;
  private viewportWait: ViewportWait | undefined;
  private upgrade: { cancel: () => void; backend?: LiveBackend; canvas?: HTMLCanvasElement } | undefined;
  /** The caller's still, until the canvas shows a frame of its own. */
  private painted: PaintedStill | undefined;
  /** Live in place of a still of another palette: it starts on the finished frame that still would have shown. */
  private inPlaceOfStill = false;
  private readonly listeners = new Map<PlayerEvent, Set<Listener>>();
  private readonly durationMs: number;
  private readonly host: EngineHost;
  private readonly scheduler: Scheduler;
  private readonly source: SceneSource;
  private readonly creation = new AbortController();
  private readonly ref: ArtworkRef | undefined;
  private readonly icon: IconRef | undefined;
  readonly ready: Promise<void>;

  constructor(
    canvas: HTMLCanvasElement,
    source: SceneSource | string,
    private readonly options: PlayerOptions,
  ) {
    if (options.crop) {
      const { x, y, width, height } = options.crop;
      if (![x, y, width, height].every(Number.isFinite) || x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > 1 || y + height > 1) {
        throw new TypeError('crop must be a positive window inside the unit square');
      }
    }
    this.currentCanvas = canvas;
    this.painted = options.paintedStill;
    this.source = typeof source === 'string' ? { sceneJson: source } : source;
    this.ref = isArtworkRef(this.source) ? this.source : undefined;
    this.icon = isIconRef(this.source) ? this.source : undefined;
    this.durationMs = options.durationMs && options.durationMs > 0 ? options.durationMs : DEFAULT_DURATION_MS;
    this.host = options.engineHost ?? getEngineHost();
    this.scheduler = options.scheduler ?? getScheduler();
    this.size = pixelSize(
      options.width ?? canvas.clientWidth ?? canvas.width,
      options.height ?? canvas.clientHeight ?? canvas.height,
      options.dpr ?? (typeof devicePixelRatio === 'number' ? devicePixelRatio : 1),
    );
    this.ready = this.init().catch((error) => {
      this.mode = 'none';
      this.fail(toWatercolourError(error));
    });
  }

  get canvas(): HTMLCanvasElement {
    return this.currentCanvas;
  }

  get state(): PlayerState {
    const b = this.backend;
    return {
      mode: this.mode,
      motion: this.motion,
      playing: b?.playing ?? false,
      finished: b?.finished ?? false,
      seeking: b?.seeking ?? false,
      progress: b?.progress ?? 0,
      easedProgress: b?.easedProgress ?? 0,
      error: this.error,
      fallbackReason: this.fallbackReason,
      detail: b?.detail,
      simResolution: b?.simResolution,
      totalTicks: b?.totalTicks,
      released: b?.isReleased,
    };
  }

  on(event: PlayerEvent, listener: (payload: never) => void): () => void {
    let set = this.listeners.get(event);
    if (!set) {
      set = new Set();
      this.listeners.set(event, set);
    }
    set.add(listener as Listener);
    return () => set?.delete(listener as Listener);
  }

  play(): void {
    this.backend?.play();
    this.emit('statechange');
  }

  pause(): void {
    this.backend?.pause();
    this.emit('statechange');
  }

  reset(): void {
    this.backend?.reset();
    this.emit('statechange');
  }

  seek(progress: number): void {
    this.backend?.seek(progress);
    this.emit('statechange');
  }

  seekTo(progress: number): void {
    this.backend?.seekTo(progress);
    this.emit('statechange');
  }

  finishImmediately(): void {
    this.backend?.finish();
    this.emit('statechange');
  }

  paint(ops: readonly TimedOp[], clock: LiveClock): void {
    this.backend?.paint?.(ops, clock);
    this.emit('statechange');
  }

  resize(width: number, height: number, dpr?: number): void {
    this.size = pixelSize(width, height, dpr ?? (typeof devicePixelRatio === 'number' ? devicePixelRatio : 1));
    this.backend?.resize(this.size);
    this.upgrade?.backend?.resize(this.size);
  }

  async exportPng(width: number, height: number): Promise<Uint8Array> {
    await this.ready;
    if (!this.backend?.exportPng) throw new WatercolourError('Engine', `export requires live mode (current: ${this.mode})`);
    return this.backend.exportPng(width, height);
  }

  async exportStrip(frames: number, size: number): Promise<{ strip: Uint8Array; manifest: BakedManifest }> {
    await this.ready;
    const backend = this.backend;
    if (!(backend instanceof LiveBackend)) {
      throw new WatercolourError('Engine', `export requires live mode (current: ${this.mode})`);
    }
    const strip = await backend.exportStrip(frames, size);
    const manifest = backend.exportManifest(frames, size, this.durationMs);
    this.emit('statechange');
    return { strip, manifest };
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    this.creation.abort();
    this.viewportWait?.cancel();
    this.abandonUpgrade();
    this.backend?.dispose();
    this.backend = undefined;
    this.listeners.clear();
  }

  private async init(): Promise<void> {
    // The constructor runs this synchronously; listeners attach after it returns.
    await Promise.resolve();
    const presentation = getPresentation();
    if (presentation === 'off') {
      this.mode = 'none';
      if (!this.disposed) this.emit('statechange');
      return;
    }
    // Nothing below the fold is simulated or decoded, and no live slot is
    // taken for it, until it comes near the viewport.
    this.viewportWait = waitNearViewport(this.currentCanvas);
    await this.viewportWait.ready;
    if (this.disposed) return;
    const still = presentation === 'still';
    // A still draws assets, so it reads their availability first; anything
    // else reads it only when the mode depends on it (see `resolveFirst`).
    const engineReady = this.host.ready && !this.host.booting;
    const driven = !this.options.releaseAfterFinish;
    // A still already painted is not blanked for a reveal, so the engine being ready does not make this player live.
    const stillFirst =
      !still &&
      (!engineReady || this.painted !== undefined) &&
      (this.options.mode ?? 'auto') === 'auto' &&
      this.options.stillUntilReady !== false &&
      !(driven && this.customised());
    // The painted still is the static asset, so there is nothing to look up
    // and the bundled-asset map stays unloaded, unless a palette asked for
    // by name may not be the one it was painted in.
    const paintedStatic = this.painted !== undefined && (still || stillFirst || this.options.mode === 'static');
    let assets: Availability | undefined = paintedStatic
      ? { hasBaked: false, hasStatic: true, stillOfOtherPalette: stillFirst && (await this.stillOfOtherPalette()) }
      : still || stillFirst
        ? await this.availability()
        : undefined;
    if (this.disposed) return;
    // A still that will not run live never asks for an adapter: the probe is
    // a round trip to the GPU process that an asset, or nothing, does not need.
    const drawsAsset = still
      ? assets!.hasStatic || assets!.hasBaked || this.options.liveStill === false
      : stillFirst && assets!.hasStatic && !assets!.stillOfOtherPalette;
    const capabilities = drawsAsset ? NO_GPU : await (this.options.capabilities ?? detectCapabilities)();
    if (this.disposed) return;
    const motionRequest = still ? 'reduced' : (this.options.motion ?? 'auto');
    this.motion = resolveMotion(motionRequest, capabilities.reducedMotion);
    const resolveFirst = (available: Availability) =>
      resolveMode({
        requested: this.options.mode ?? 'auto',
        motion: motionRequest,
        capabilities,
        capReached: this.host.capReached,
        ...available,
        releaseAfterFinish: this.options.releaseAfterFinish,
        customised: this.customised(),
        still,
        liveStill: this.options.liveStill,
        engineReady: stillFirst ? false : undefined,
      });
    // Live whatever the assets: the bundled-asset map is left unloaded until
    // live fails, so a page of live artwork never fetches it.
    const liveRegardless = !assets && ASSET_CASES.every((available) => resolveFirst(available) === 'live');
    if (!assets && !liveRegardless) {
      assets = await this.availability();
      if (this.disposed) return;
    }
    const first = assets ? resolveFirst(assets) : 'live';
    if (first !== 'live') {
      // An explicit `live` request that resolveMode downgraded (usually the
      // instance cap) is a real fallback: report why instead of silently
      // drawing the baked asset. A still is not one: the viewer chose it.
      if (this.options.mode === 'live' && !still) {
        const capReached = this.host.capReached;
        const gpuOk = capabilities.webgpu && capabilities.adapter;
        const error = new WatercolourError(
          capReached ? 'InstanceLimit' : gpuOk ? 'AssetMissing' : 'WebGpuUnavailable',
          capReached
            ? `live unavailable: ${this.host.maxLiveInstances} live instances already (maxLiveInstances)`
            : gpuOk
              ? 'live unavailable: no baked asset at this resolution'
              : 'live unavailable: WebGPU is not available',
        );
        this.fallbackReason = `live: ${error.code}: ${error.message}`;
        this.emit('fallback', { from: 'live', error } satisfies FallbackDetail);
      }
      if (import.meta.env.DEV && !(this.options.mode !== undefined && this.options.mode !== 'auto' && first === this.options.mode)) {
        const reason = still
          ? 'still presentation'
          : drawsAsset
            ? engineReady
              ? 'still already painted'
              : 'engine not ready'
            : !capabilities.webgpu || !capabilities.adapter
            ? 'no WebGPU adapter'
            : this.host.capReached
              ? `instance cap reached (${this.host.maxLiveInstances})`
              : this.motion === 'reduced'
                ? 'reduced motion'
                : 'no assets';
        console.warn(`[watercolour] ${this.assetKey()?.id ?? 'player'} resolved ${this.options.mode ?? 'auto'} -> ${first} (${reason})`);
      }
    }
    this.inPlaceOfStill = stillFirst && first === 'live' && assets?.stillOfOtherPalette === true && (driven || this.painted !== undefined);
    const known = assets;
    await this.start([first], async () => fallbackOrder(first, known ?? (await this.availability())));
    if (stillFirst && driven && upgradableStill(this.backend)) this.upgradeWhenReady(known!);
  }

  /** See `PlayerOptions.stillUntilReady`. */
  private upgradeWhenReady(assets: Availability): void {
    const begin = () => {
      upgrade.cancel();
      void this.goLive(assets);
    };
    const upgrade = { cancel: this.host.onReady(begin) };
    this.upgrade = upgrade;
    if (this.host.ready && !this.host.booting) begin();
  }

  private async goLive(assets: Availability): Promise<void> {
    const capabilities = await (this.options.capabilities ?? detectCapabilities)();
    const still = this.backend;
    const upgrade = this.upgrade;
    if (this.disposed || !upgrade || !upgradableStill(still)) return;
    const motionRequest = this.options.motion ?? 'auto';
    const resolved = resolveMode({ requested: 'auto', motion: motionRequest, capabilities, capReached: this.host.capReached, ...assets });
    if (resolved !== 'live') {
      this.upgrade = undefined;
      return;
    }
    const canvas = still.canvas.cloneNode(false) as HTMLCanvasElement;
    canvas.style.visibility = 'hidden';
    still.canvas.after(canvas);
    upgrade.canvas = canvas;
    let swapped = false;
    const swap = (live: LiveBackend) => {
      swapped = true;
      this.upgrade = undefined;
      canvas.style.cssText = still.canvas.style.cssText;
      still.canvas.remove();
      still.dispose();
      this.releasePainted();
      live.observe();
      this.backend = live;
      this.currentCanvas = canvas;
      this.mode = 'live';
      this.motion = resolveMotion(motionRequest, capabilities.reducedMotion);
      this.emit('ready');
      this.emit('statechange');
    };
    const callbacks: BackendCallbacks = {
      onFinished: () => {
        if (!swapped) return;
        this.emit('finished');
        this.emit('statechange');
      },
      onFault: (error) => {
        if (swapped) this.handleFault(error);
        else this.abandonUpgrade();
      },
      onProgress: (progress, seeking) => {
        if (swapped) this.options.onProgress?.(progress, seeking);
        else if (upgrade.backend?.finished) swap(upgrade.backend);
      },
      onUnpresented: () => {
        if (!swapped) this.abandonUpgrade();
      },
    };
    try {
      upgrade.backend = await LiveBackend.create(
        canvas,
        this.source,
        this.durationMs,
        this.size,
        this.host,
        this.scheduler,
        callbacks,
        { ...this.options, detail: BAKED_DETAIL, simResolution: undefined },
        this.creation.signal,
        undefined,
        true,
      );
    } catch {
      if (this.upgrade === upgrade) this.abandonUpgrade();
      return;
    }
    if (this.upgrade !== upgrade) {
      upgrade.backend.dispose();
      return;
    }
    upgrade.backend.resize(this.size);
    upgrade.backend.finish(true);
  }

  /** Leaves the still in place. */
  private abandonUpgrade(): void {
    const upgrade = this.upgrade;
    if (!upgrade) return;
    this.upgrade = undefined;
    upgrade.cancel();
    upgrade.backend?.dispose();
    upgrade.canvas?.remove();
  }

  /**
   * A baked icon source resolves to its `lucide-<name>` set like any artwork;
   * an unbaked one has no assets, so its plain-SVG fallback is the guaranteed
   * last rung below `live`.
   */
  private async availability(): Promise<Availability> {
    const [strip, manifest, final, stillOfOtherPalette] = await Promise.all([
      this.assetOk('strip'),
      this.assetOk('manifest'),
      this.assetOk('final'),
      this.stillOfOtherPalette(),
    ]);
    return { hasBaked: this.bakedServesSize() && strip && manifest, hasStatic: this.icon ? true : final, stillOfOtherPalette };
  }

  /** The default palette has a still of its own wherever there is one, so only another loads the bundled-asset map to answer. */
  private async stillOfOtherPalette(): Promise<boolean> {
    const key = this.assetKey();
    if (!key || sourcePalette(key.id, key.palette) === defaultPaletteFor(key.id)) return false;
    return assetOfOtherPalette(key, await this.finalVariant(), this.options);
  }

  /** The final the static rung draws at this size. */
  private async finalVariant(): Promise<'final' | 'final-small'> {
    return stillVariant(sourceEdge(this.size, this.options.crop), await this.assetOk('final-small'));
  }

  private customised(): boolean {
    const ref = this.ref ?? this.icon;
    return ref?.seed !== undefined || ref?.intensity !== undefined;
  }

  private assetKey(): AssetKey | undefined {
    if (this.ref) return this.ref;
    if (this.icon) return iconAssetKey(this.icon.name, this.icon.palette, this.icon.surface);
    return undefined;
  }

  /** Withholding baked at hero sizes lets `resolveMode` pick static instead. */
  private bakedServesSize(): boolean {
    return bakedServesEdge(sourceEdge(this.size, this.options.crop));
  }

  private async assetOk(variant: AssetVariant): Promise<boolean> {
    const key = this.assetKey();
    if (key) return assetAvailable(key, variant, this.options);
    return Boolean(this.options.assets?.[variant]);
  }

  /** `fallbacks` extends the chain once, when every mode in it has failed. */
  private async start(chain: ResolvedMode[], fallbacks?: () => Promise<ResolvedMode[]>): Promise<void> {
    let lastError: WatercolourError | undefined;
    const modes = [...chain];
    let more = fallbacks;
    for (let i = 0; ; i++) {
      if (this.disposed) return;
      if (i === modes.length && more) {
        modes.push(...(await more()));
        more = undefined;
        if (this.disposed) return;
      }
      const mode = modes[i];
      if (mode === undefined || mode === 'none') break;
      try {
        this.backend = await this.createBackend(mode);
        if (this.disposed) {
          this.backend.dispose();
          this.backend = undefined;
          return;
        }
        this.currentCanvas = this.backend.canvas;
        // Any other backend draws to the canvas, over the painted still. Live
        // run to its end presents nothing until then, and releases it there.
        const settles = mode === 'live' && this.autoplayAction(this.options.releaseAfterFinish) === 'finish';
        if (!settles && !(this.backend instanceof PaintedStillBackend)) this.releasePainted();
        this.mode = mode;
        this.error = undefined;
        this.emit('ready');
        this.autoplay();
        this.emit('statechange');
        return;
      } catch (error) {
        if (this.disposed) return;
        lastError = toWatercolourError(error);
        this.fallbackReason = `${mode}: ${lastError.code}: ${lastError.message}`;
        if (import.meta.env.DEV) console.warn(`[watercolour] ${this.assetKey()?.id ?? 'player'} fell back ${mode} -> ${lastError.code}: ${lastError.message}`);
        this.emit('fallback', { from: mode, error: lastError } satisfies FallbackDetail);
      }
    }
    this.mode = 'none';
    if (lastError) this.fail(lastError);
    else this.emit('statechange');
  }

  private autoplay(): void {
    if (!this.backend) return;
    const action = this.autoplayAction(this.options.releaseAfterFinish);
    if (action === 'finish') this.backend.finish(true);
    else if (action === 'play') this.backend.play();
  }

  private autoplayAction(releaseAfterFinish: boolean | undefined): 'finish' | 'play' | 'wait' {
    return this.options.startFinished || this.inPlaceOfStill ? 'finish' : autoplayAction(this.motion, this.options.autoplay, releaseAfterFinish);
  }

  private createBackend(mode: ResolvedMode): Promise<Backend> {
    const callbacks: BackendCallbacks = {
      onFinished: () => {
        this.emit('finished');
        this.emit('statechange');
      },
      onFault: (error) => this.handleFault(error),
      onProgress: this.painted
        ? (progress, seeking) => {
            this.releasePainted();
            this.options.onProgress?.(progress, seeking);
          }
        : this.options.onProgress,
    };
    switch (mode) {
      case 'live': {
        const create = (endTurn?: () => void) =>
          LiveBackend.create(this.currentCanvas, this.source, this.durationMs, this.size, this.host, this.scheduler, callbacks, this.options, this.creation.signal, endTurn);
        const still = this.options.releaseAfterFinish && this.autoplayAction(true) === 'finish';
        if (!still) return create();
        // Every path out of the turn ends it; a turn left open blocks every later still.
        // Creating the instance is a long task's worth on a slow phone; it waits for a frame
        // with budget rather than joining the task that finished the still before it.
        return this.host.stillTurn().then(async (endTurn) => {
          try {
            this.creation.signal.throwIfAborted();
            await this.scheduler.whenBudget();
            this.creation.signal.throwIfAborted();
            return await create(endTurn);
          } catch (error) {
            endTurn();
            throw error;
          }
        });
      }
      case 'baked':
        return this.resolveUrls(['manifest', 'strip']).then(([manifest, strip]) =>
          BakedBackend.create(this.currentCanvas, { manifest, strip }, this.durationMs, this.size, this.scheduler, callbacks, this.options),
        );
      case 'static':
        if (this.painted) return Promise.resolve(PaintedStillBackend.create(this.currentCanvas, this.painted, callbacks));
        return this.assetOk('final').then((hasFinal): Promise<Backend> =>
          iconStaticBackend(this.icon, hasFinal) === 'svg'
            ? IconSvgBackend.create(this.currentCanvas, this.icon!, this.size, callbacks)
            : this.createStatic(callbacks),
        );
      case 'none':
        return Promise.reject(new WatercolourError('AssetMissing', 'no asset available for this artwork'));
    }
  }

  private async createStatic(callbacks: BackendCallbacks): Promise<Backend> {
    const variant = await this.finalVariant();
    const [url] = await this.resolveUrls([variant]);
    const larger = variant === 'final-small' ? () => this.resolveUrls(['final']).then(([full]) => full!) : undefined;
    return StaticBackend.create(this.currentCanvas, url!, this.size, callbacks, larger, this.options.crop);
  }

  private async resolveUrls<const V extends readonly AssetVariant[]>(variants: V): Promise<string[]> {
    return Promise.all(
      variants.map(async (variant) => {
        const key = this.assetKey();
        const url = key ? await assetUrl(key, variant, this.options) : this.options.assets?.[variant];
        if (!url) throw new WatercolourError('AssetMissing', `no ${variant} asset for ${key?.id ?? 'scene document'}`);
        return url;
      }),
    );
  }

  /** A backend died underneath us (device lost, render error); move down the chain without live. */
  private handleFault(error: WatercolourError): void {
    if (this.disposed || !this.backend) return;
    const from = this.backend.mode;
    this.backend.dispose();
    this.backend = undefined;
    this.fallbackReason = `${from}: ${error.code}: ${error.message}`;
    this.emit('fallback', { from, error } satisfies FallbackDetail);
    void Promise.all([this.assetOk('strip'), this.assetOk('manifest'), this.assetOk('final')]).then(([strip, manifest, final]) =>
      this.start(fallbackOrder(from, { hasBaked: strip && manifest, hasStatic: final })),
    );
  }

  private releasePainted(): void {
    const painted = this.painted;
    this.painted = undefined;
    painted?.release();
  }

  private fail(error: WatercolourError): void {
    this.error = error;
    this.emit('error', error);
    this.emit('statechange');
  }

  private emit(event: PlayerEvent, payload?: unknown): void {
    const set = this.listeners.get(event);
    if (!set) return;
    for (const listener of Array.from(set)) listener(payload);
  }
}

export function createArtworkPlayer(
  canvas: HTMLCanvasElement,
  source: SceneSource | string,
  options: PlayerOptions = {},
): ArtworkPlayer {
  return new Player(canvas, source, options);
}
