import { DocsChoice } from "../choice/choice.svelte.js";

export type Hosting = "managed" | "self-host";

/** How the reader runs Nocturne: on a managed service, or on their own server. */
// @wc-ignore
export const hosting = new DocsChoice<Hosting>("nocturne-docs:hosting", ["managed", "self-host"]);
