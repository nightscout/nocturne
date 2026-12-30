// Mirrors the Rust `CurrentBg` (camelCase) emitted by `get_current_glucose` / the
// `glucose-updated` event. `sgvMgdl`/`deltaMgdl` are mg/dL — display-unit conversion is the UI's job.
export type Reading = {
  sgvMgdl: number;
  deltaMgdl: number | null;
  direction: string | null;
  /**
   * The side of the sensor's range glucose was past, so `sgvMgdl` is a stand-in; null for a
   * measurement.
   */
  outsideSensorRange: string | null;
  /** When the reading was taken, by this device's clock: the Rust side has taken out the difference. */
  mills: number;
  /** The server's `GlucoseStatus`; see `glucoseTileVariant`. */
  status: string | null;
  /** The age past which the server calls a reading stale; null from an older server. */
  staleAfterMills: number | null;
};

// Mirrors the Rust `ClockFaceSummary` returned by `list_clock_faces` — one of the linked user's
// clock faces for the floating-clock picker. `id` is the public-display capability the overlay opens.
export type ClockFaceOption = {
  id: string;
  name: string;
};
