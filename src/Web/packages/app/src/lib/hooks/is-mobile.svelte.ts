import { onMount } from "svelte";
import { MediaQuery } from "svelte/reactivity";

const MOBILE_BREAKPOINT = 768;

export class IsMobile extends MediaQuery {
  constructor() {
    super(`max-width: ${MOBILE_BREAKPOINT - 0.02}px`);
  }
}

let hydrated = $state(false);

/**
 * Whether the dashboard has the layout of a phone. Hydration has to draw what the server drew,
 * which knows the window from this device's last visit (`wideWindow`), so until then that answer
 * stands. The layout and the page both ask, since one of them has the menu button.
 */
export class DashboardOnPhone {
  private readonly mobile = new IsMobile();
  private readonly servedWide: () => boolean | undefined;

  constructor(servedWide: () => boolean | undefined) {
    this.servedWide = servedWide;
    onMount(() => {
      hydrated = true;
    });
  }

  get current(): boolean {
    return hydrated ? this.mobile.current : !this.servedWide();
  }
}
