/**
 * Stand-in for `svelte/motion`'s `prefersReducedMotion`, whose value a test sets through
 * `motion.reduced` and which, like the real one, is reactive. Install with
 * `vi.mock("svelte/motion", async (importOriginal) => ({ ...(await importOriginal<typeof
 * import("svelte/motion")>()), prefersReducedMotion: (await
 * import("#lib/test-stubs/reduced-motion.svelte.js")).prefersReducedMotion }))`.
 */
export const motion = $state({ reduced: false });

export const prefersReducedMotion = {
  get current(): boolean {
    return motion.reduced;
  },
};
