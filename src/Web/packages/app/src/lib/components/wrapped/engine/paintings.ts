// The story's watercolours, painted ahead of time by tools/wrapped-paintings: the watercolour engine
// blocks the main thread for seconds on a slow device, and the story would play through it.
import dusk from "./paintings/horizon-dusk.webp";
import ember from "./paintings/horizon-ember.webp";
import moonlight from "./paintings/horizon-moonlight.webp";
import slate from "./paintings/horizon-slate.webp";
import water from "./paintings/horizon-water.webp";
import crew1 from "./paintings/crew-1.webp";
import crew2 from "./paintings/crew-2.webp";
import crew3 from "./paintings/crew-3.webp";
import crew4 from "./paintings/crew-4.webp";
import crew5 from "./paintings/crew-5.webp";
import crew6 from "./paintings/crew-6.webp";

/** The sky's horizons, by the water-ui palette each is painted in. */
export const HORIZONS = { dusk, moonlight, slate, water, ember };

export type HorizonPalette = keyof typeof HORIZONS;

/** The washes behind the initials of the people on the crew slide. */
export const CREW_WASHES = [crew1, crew2, crew3, crew4, crew5, crew6];
