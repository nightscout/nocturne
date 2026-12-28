import { onMount } from "svelte";
import { browser } from "$app/env";

/**
 * Whether the component being initialised renders the server's HTML: on the server, and on the
 * client while a server-rendered page hydrates. The root layout marks the document from its
 * `onMount`, which runs after every component of that pass has initialised, so one created later (a
 * soft navigation, a block that opens) reads false.
 *
 * Watercolour reads it because the library keeps a still the server painted only for the instance
 * that hydrates it; one mounted on the client alone draws to its canvas.
 *
 * Call during component initialisation.
 */
export function rendersServerHtml(): boolean {
  return !browser || !("hydrated" in document.documentElement.dataset);
}

/**
 * False while the component must render what the server did (see {@link rendersServerHtml}), true
 * from its mount on. Markup that depends on what only the device knows (a stored preference, the
 * connection) branches on `current`, so hydration matches the server and the device's answer
 * follows in the same task.
 *
 * Call during component initialisation.
 */
export function pastHydration(): { readonly current: boolean } {
  let past = $state(!rendersServerHtml());
  onMount(() => {
    past = true;
  });
  return {
    get current() {
      return past;
    },
  };
}
