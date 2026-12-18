import type { IconHints } from '../types';
import iconHints from '../../scripts/icon-hints.json';

/**
 * The library's built-in per-icon tuning, keyed by Lucide name. The
 * ink-and-wash mapping draws every Lucide stroke as a line over one loose
 * underwash, so it needs no per-icon rescue for silhouettes or mark counts;
 * the table only holds touches the geometry cannot state, such as the hole
 * lifted out of the wash inside a key's bow. Coordinates are in the `lucide`
 * package's 24 grid (`render_lucide` lists each icon's subpaths). One table
 * lives in `scripts/icon-hints.json`, read here by the browser and by the
 * bake example from disk, so both stay in step.
 */
export const ICON_HINTS: Readonly<Record<string, IconHints>> =
  iconHints as unknown as Readonly<Record<string, IconHints>>;