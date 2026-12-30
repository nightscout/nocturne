import { goto } from "$app/navigation";
import { resolve } from "$app/paths";
import { hashOf, type Screen } from "./screens.js";

export function open(screen: Screen, { replace = false } = {}): void {
  // The screen moves the focus to its own heading.
  // eslint-disable-next-line svelte/no-navigation-without-resolve -- the resolved page plus a hash
  void goto(`${resolve("/docs/setup-guide")}${hashOf(screen)}`, {
    reset: false,
    replaceState: replace,
  });
}
