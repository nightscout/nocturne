/**
 * The engine boot on its own, for a host that wants it running before its
 * components load: `import { prewarmEngine } from 'water-ui/prewarm'` pulls in
 * the engine host and nothing of the component library.
 */
import { getEngineHost } from './api/engine-host';

export { getEngineHost, configureEngineHost } from './api/engine-host';
export { getPresentation, setPresentation } from './api/presentation';
export { EARLY_BOOT_SCRIPT } from './api/capabilities';

const wasmUrls = import.meta.glob('./wasm/water_ui_bg.wasm', { query: '?url', import: 'default', eager: true }) as Record<string, string>;

/**
 * Where the engine's wasm is served from, or `undefined` when the bindings
 * are not built. For a preload hint in the document head, so the download
 * starts with the page instead of with the script that asks for it:
 * `<link rel="preload" as="fetch" type="application/wasm" crossorigin href={engineWasmUrl}>`.
 * `crossorigin` is required for the engine's own `fetch` to reuse it.
 */
export const engineWasmUrl: string | undefined = Object.values(wasmUrls)[0];

/**
 * Starts the engine boot now: the adapter request, the module fetch and
 * compile, the device and its pipelines, overlapped. Call it as early as a
 * script runs (before hydration is fine; it touches no DOM), and artwork that
 * mounts later finds the engine ready or part-way there instead of starting
 * it.
 *
 * Does nothing on the server, and nothing unless the presentation is
 * `animated`: a host that restores a `still` or `off` preference calls
 * `setPresentation` first. Resolves `true` once the engine is ready, `false`
 * when there is no usable GPU; it never rejects.
 */
export function prewarmEngine(): Promise<boolean> {
  if (typeof window === 'undefined') return Promise.resolve(false);
  return getEngineHost().warm();
}
