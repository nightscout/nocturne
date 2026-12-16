import { getPresentation } from './presentation';

export interface Capabilities {
  /** `navigator.gpu` exists. */
  webgpu: boolean;
  /** `requestAdapter()` returned one. Chrome exposes `navigator.gpu` on machines with no usable adapter. */
  adapter: boolean;
  reducedMotion: boolean;
  offscreenCanvas: boolean;
  /** Why live mode is unavailable, when it is. */
  reason?: string;
}

interface GpuLike {
  requestAdapter(options?: { powerPreference?: 'high-performance' | 'low-power' }): Promise<unknown>;
}

/** What the engine asks WebGPU for, so the probe tests the adapter it will get. */
const ADAPTER_OPTIONS = { powerPreference: 'high-performance' } as const;

export interface CapabilityEnvironment {
  gpu?: GpuLike | null;
  matchMedia?: (query: string) => { matches: boolean };
  offscreenCanvas?: boolean;
}

/**
 * What {@link EARLY_BOOT_SCRIPT} leaves on `globalThis.__waterUiBoot`: the
 * adapter request and the device request made on it, both already under way.
 */
export interface EarlyBoot {
  adapter: Promise<unknown>;
  device?: Promise<unknown>;
}

/**
 * An inline script for the document head that asks WebGPU for the engine's
 * adapter and device while the page's own scripts are still downloading. The
 * two requests are a chain of round trips to the GPU process (about 80-130 ms
 * and 30 ms, measured) that nothing else in the boot can overlap unless it
 * starts this early. The capability probe and the engine host pick the result
 * up; without the script they make the same requests themselves.
 *
 * Emit it only when the presentation will be `animated`: it opens a device.
 */
export const EARLY_BOOT_SCRIPT =
  "(function(){var g=navigator.gpu;if(!g||window.__waterUiBoot)return;try{var a=g.requestAdapter({powerPreference:'high-performance'});" +
  "var d=a.then(function(x){return x?x.requestDevice({label:'water-ui',requiredFeatures:x.features.has('timestamp-query')?['timestamp-query']:[]}):null});" +
  "a.catch(function(){});d.catch(function(){});window.__waterUiBoot={adapter:a,device:d}}catch(e){}})()";

function earlyBoot(): EarlyBoot | undefined {
  return (globalThis as { __waterUiBoot?: EarlyBoot }).__waterUiBoot;
}

/** Whether {@link EARLY_BOOT_SCRIPT} ran and its device has not been taken. */
export function hasEarlyDevice(): boolean {
  return earlyBoot()?.device !== undefined;
}

/** The device {@link EARLY_BOOT_SCRIPT} asked `adapter` for, once; `undefined` if it asked for none. */
export async function takeEarlyDevice(adapter: unknown): Promise<unknown> {
  const early = earlyBoot();
  if (!early?.device || !adapter) return undefined;
  try {
    if ((await early.adapter) !== adapter) return undefined;
    const device = early.device;
    early.device = undefined;
    return (await device) ?? undefined;
  } catch {
    return undefined;
  }
}

function browserEnvironment(): CapabilityEnvironment {
  const nav = typeof navigator === 'undefined' ? undefined : (navigator as Navigator & { gpu?: GpuLike });
  const early = earlyBoot();
  // The early script's adapter answers the probe; any other request is the browser's.
  const gpu: GpuLike | null | undefined = nav?.gpu && early ? { requestAdapter: () => early.adapter } : nav?.gpu;
  return {
    gpu: gpu ?? null,
    matchMedia: typeof matchMedia === 'function' ? (q) => matchMedia(q) : undefined,
    offscreenCanvas: typeof OffscreenCanvas !== 'undefined',
  };
}

/** `onAdapter` receives the adapter the probe was handed, if any. */
export async function probeCapabilities(
  env: CapabilityEnvironment = browserEnvironment(),
  onAdapter?: (adapter: unknown) => void,
): Promise<Capabilities> {
  const reducedMotion = env.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false;
  const offscreenCanvas = env.offscreenCanvas ?? false;
  if (!env.gpu) {
    return { webgpu: false, adapter: false, reducedMotion, offscreenCanvas, reason: 'navigator.gpu is not available' };
  }
  try {
    const adapter = await env.gpu.requestAdapter(ADAPTER_OPTIONS);
    if (!adapter) {
      return { webgpu: true, adapter: false, reducedMotion, offscreenCanvas, reason: 'no WebGPU adapter' };
    }
    onAdapter?.(adapter);
    return { webgpu: true, adapter: true, reducedMotion, offscreenCanvas };
  } catch (error) {
    return {
      webgpu: true,
      adapter: false,
      reducedMotion,
      offscreenCanvas,
      reason: `requestAdapter failed: ${error instanceof Error ? error.message : String(error)}`,
    };
  }
}

let cached: Promise<Capabilities> | undefined;
let probedAdapter: unknown;

/** Probed once per page; `prefers-reduced-motion` is re-read live by callers that need it (see `playback`). */
export function detectCapabilities(): Promise<Capabilities> {
  cached ??= probeCapabilities(browserEnvironment(), (adapter) => (probedAdapter = adapter));
  return cached;
}

/**
 * The adapter the page probe was handed, once. It has opened no device, so
 * the engine can open its own on it instead of asking WebGPU a second time.
 */
export function takeProbedAdapter(): unknown {
  const adapter = probedAdapter;
  probedAdapter = undefined;
  return adapter;
}

export function resetCapabilitiesCache(): void {
  cached = undefined;
  probedAdapter = undefined;
}

/**
 * Whether a host should skip its own animation: the OS asks for reduced
 * motion, or the presentation preference is `still` or `off`.
 */
export function prefersReducedMotion(): boolean {
  if (getPresentation() !== 'animated') return true;
  return typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
}
