/**
 * Title and Favicon Service
 *
 * Manages dynamic browser title and favicon updates based on current glucose values. Integrates
 * with the existing alarm system for flashing behavior.
 */

import { browser } from "$app/env";
import type { TitleFaviconSettings } from "#lib/components/settings/title-favicon-settings.js";
import { bg as formatBg, bgDelta as formatBgDelta } from "#lib/utils/formatting.js";
import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
import { directionGlyph, shownDirection, type GlucoseTileVariant } from "@nocturne/ui/glucose";
import { renderGlucoseIcon } from "@nocturne/ui/glucose-icon";
import type { AlarmVisualSettings, GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { getGlucoseTileVariant, getGlucoseVariantProperty } from "#lib/utils/glucose-status.js";
import { getEngineHost } from "water-ui";

/** Resolve CSS variable to its computed value */
function resolveCssVar(name: string): string {
  if (!browser) return "#000000"; // fallback for SSR
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

/** The resolved colour of a status variant; neutral takes the muted colour. */
const statusColor = (variant: GlucoseTileVariant) =>
  resolveCssVar(getGlucoseVariantProperty(variant) ?? "--muted-foreground");

/** Disconnected/stale state color - resolves from CSS variable */
const DISCONNECTED_COLOR = () => resolveCssVar("--muted-foreground");

/** Status labels for alarm display */
const STATUS_LABELS: Record<GlucoseTileVariant, string> = {
  "very-high": "⚠️ HIGH",
  high: "HIGH",
  "in-range": "",
  low: "LOW",
  "very-low": "⚠️ VERY LOW",
  neutral: "",
};

/** Service for managing dynamic browser title and favicon */
export class TitleFaviconService {
  // State
  private initialized = false;
  private canvas: HTMLCanvasElement | null = null;
  private ctx: CanvasRenderingContext2D | null = null;
  private originalFavicon: string = "";
  private linkElement: HTMLLinkElement | null = null;
  private originalTitle: string = "";

  // Flash animation state
  private flashInterval: ReturnType<typeof setInterval> | null = null;
  private isFlashOn = false;
  private currentAlarmVisual: AlarmVisualSettings | null = null;

  // Current values for flashing
  private currentBg: number | null = null;
  private currentSide: SensorRangeSide | undefined;
  private currentStatus: GlucoseTileVariant = "neutral";
  private currentTitle = "";

  private lastFavicon: { bg: number | null; variant: GlucoseTileVariant; muted: boolean } | null =
    null;
  private classObserver: MutationObserver | null = null;
  /** The favicon to draw once the engine boot in progress is over; see {@link paintFavicon}. */
  private pendingFavicon: (() => string) | null = null;

  /** Initialize the service - call once on app startup */
  initialize(): void {
    if (!browser || this.initialized) return;

    // Store original title
    this.originalTitle = document.title;

    // Create canvas for favicon generation
    this.canvas = document.createElement("canvas");
    this.canvas.width = 32;
    this.canvas.height = 32;
    this.ctx = this.canvas.getContext("2d");

    // Get the existing favicon link element
    this.linkElement = document.querySelector('link[rel="icon"]');
    if (this.linkElement) {
      this.originalFavicon = this.linkElement.href;
    } else {
      // Create one if it doesn't exist
      this.linkElement = document.createElement("link");
      this.linkElement.rel = "icon";
      this.linkElement.type = "image/png";
      document.head.appendChild(this.linkElement);
    }

    this.classObserver = new MutationObserver(() => this.redrawFavicon());
    this.classObserver.observe(document.documentElement, {
      attributes: true,
      attributeFilter: ["class"],
    });

    this.initialized = true;
  }

  /**
   * Update the browser title and favicon based on current glucose data
   *
   * @param bg - Current blood glucose value, null when the newest reading has none. The title and
   *   the favicon then drop a value they show, and else stay the page's own
   * @param direction - Trend direction
   * @param delta - Change over 5 minutes in mg/dL, null when the server has none
   * @param settings - Title/favicon settings
   * @param variant - The server's status for this reading, through `getGlucoseTileVariant`
   * @param isDisconnected - Whether the client is disconnected from server
   * @param isStale - Whether the data is stale (old)
   * @param timeSinceReading - Human-readable time since last reading (e.g., "5m ago")
   * @param side - The side of the sensor's range the reading was past. The favicon then has no
   *   value, since the word does not fit in it and the number is a stand-in
   */
  update(
    bg: number | null,
    direction: string,
    delta: number | null,
    settings: TitleFaviconSettings,
    variant: GlucoseTileVariant,
    isDisconnected: boolean = false,
    isStale: boolean = false,
    timeSinceReading: string = "",
    side?: SensorRangeSide
  ): void {
    if (!browser || !this.initialized) return;
    if (!settings.enabled) {
      this.lastFavicon = null;
      return;
    }

    if (bg === null && !this.currentTitle && !this.lastFavicon) return;

    // Store current values for flashing
    this.currentBg = bg;
    this.currentSide = side;
    this.currentStatus = variant;

    // Update title
    if (settings.showBgValue || settings.showDirection || settings.showDelta) {
      this.currentTitle = this.buildTitle(
        direction,
        delta,
        settings,
        isDisconnected,
        isStale,
        timeSinceReading
      );
      // Only update if not currently flashing (flash handles its own updates)
      if (!this.flashInterval) {
        document.title = this.currentTitle;
      }
    }

    // Update favicon - use grey when disconnected or stale
    if (!settings.faviconEnabled) {
      this.lastFavicon = null;
    } else if (this.canvas && this.ctx && this.linkElement) {
      this.lastFavicon = {
        bg: settings.faviconShowBg && !side ? bg : null,
        variant,
        muted: isDisconnected || isStale || !settings.faviconColorCoded,
      };
      this.redrawFavicon();
    }
  }

  /** Repaints the favicon from the last reading, resolving the CSS variables again. */
  private redrawFavicon(): void {
    if (!this.lastFavicon || this.flashInterval || !this.linkElement) return;
    const { bg, variant, muted } = this.lastFavicon;
    const color = muted ? DISCONNECTED_COLOR() : statusColor(variant);
    this.paintFavicon(() => this.generateFaviconDataUrl(bg, color));
  }

  /** Start flashing animation for alarms Uses AlarmVisualSettings for color and interval */
  startFlashing(visualSettings: AlarmVisualSettings): void {
    if (!browser || this.flashInterval) return;

    this.currentAlarmVisual = visualSettings;
    this.isFlashOn = true;

    this.flashInterval = setInterval(() => {
      this.isFlashOn = !this.isFlashOn;
      this.applyFlashState();
    }, visualSettings.flashIntervalMs || 1000);

    // Apply initial flash state
    this.applyFlashState();
  }

  /**
   * Flashes while the server's status for the newest reading is urgent. An undefined status (the
   * newest reading's status has not loaded yet) leaves the flash as it is, so an urgent alarm does
   * not blink off for every new reading.
   */
  syncAlarmFlash(status: GlucoseStatus | undefined, visualSettings: AlarmVisualSettings): void {
    if (status === undefined) return;
    const variant = getGlucoseTileVariant(status);
    if (variant === "very-low" || variant === "very-high") {
      this.startFlashing(visualSettings);
    } else if (this.flashInterval) {
      this.stopFlashing();
    }
  }

  /** Stop flashing animation */
  stopFlashing(): void {
    if (!browser || !this.flashInterval) return;
    clearInterval(this.flashInterval);
    this.flashInterval = null;
    this.isFlashOn = false;
    this.currentAlarmVisual = null;

    // Restore normal title and favicon
    if (this.currentTitle) {
      document.title = this.currentTitle;
    }
    if (this.lastFavicon) {
      this.redrawFavicon();
    } else if (this.linkElement && this.originalFavicon) {
      this.pendingFavicon = null;
      this.linkElement.href = this.originalFavicon;
    }
  }

  /** Apply the current flash state to title and favicon */
  private applyFlashState(): void {
    if (!browser) return;

    if (this.isFlashOn) {
      // Flash ON - show warning state
      const statusLabel = STATUS_LABELS[this.currentStatus];
      if (statusLabel) {
        document.title = this.currentSide ? statusLabel : `${statusLabel} - ${this.titleValue()}`;
      }

      // Update favicon with alarm color
      if (this.canvas && this.ctx && this.linkElement && this.currentAlarmVisual) {
        const bg = this.currentSide ? null : this.currentBg;
        const color = this.currentAlarmVisual.flashColor || statusColor(this.currentStatus);
        this.paintFavicon(() => this.generateFaviconDataUrl(bg, color));
      }
    } else {
      // Flash OFF - show normal state or blank
      document.title = this.currentTitle || this.originalTitle;

      // Show original/dim favicon
      if (this.linkElement) {
        if (this.originalFavicon) {
          this.pendingFavicon = null;
          this.linkElement.href = this.originalFavicon;
        } else if (this.canvas && this.ctx) {
          // Generate dim favicon
          const bg = this.currentSide ? null : this.currentBg;
          const color = resolveCssVar("--muted-foreground");
          this.paintFavicon(() => this.generateFaviconDataUrl(bg, color));
        }
      }
    }
  }

  private titleValue(): string {
    if (this.currentBg === null) return "--";
    return this.currentSide
      ? shownGlucose(this.currentBg, this.currentSide)
      : String(formatBg(this.currentBg));
  }

  /** Build the browser title string */
  private buildTitle(
    direction: string,
    delta: number | null,
    settings: TitleFaviconSettings,
    isDisconnected: boolean = false,
    isStale: boolean = false,
    timeSinceReading: string = ""
  ): string {
    const parts: string[] = [];

    // Add prefix if set
    if (settings.customPrefix) {
      parts.push(settings.customPrefix);
    }

    // Show connection error prominently if disconnected
    if (isDisconnected) {
      parts.push("⚠️ Connection Error");
    }

    // Build glucose info part
    const bgParts: string[] = [];

    if (settings.showBgValue) {
      bgParts.push(this.titleValue());
    }

    const hasTrend = this.currentBg !== null && !isDisconnected && !isStale;
    const shown = shownDirection(direction, this.currentSide);
    if (settings.showDirection && hasTrend && shown) {
      bgParts.push(directionGlyph(shown));
    }

    if (settings.showDelta && delta != null && hasTrend) {
      bgParts.push(formatBgDelta(delta));
    }

    if (bgParts.length > 0) {
      parts.push(bgParts.join(" "));
    }

    // Add time since reading when stale (but not disconnected - that already shows error)
    if (isStale && !isDisconnected && timeSinceReading) {
      parts.push(`(${timeSinceReading})`);
    }

    return parts.join(" - ");
  }

  /**
   * Sets the favicon to what `draw` returns, waiting out an engine boot first: drawing reads the
   * canvas back from the GPU, and a readback issued during device and pipeline creation stalls with
   * it, measured at 400 ms against 50 ms. A newer request made while waiting replaces the older
   * one, so only the latest is drawn.
   */
  private paintFavicon(draw: () => string): void {
    const engine = getEngineHost();
    const waiting = this.pendingFavicon !== null;
    if (!waiting && !engine.booting) {
      if (this.linkElement) this.linkElement.href = draw();
      return;
    }
    this.pendingFavicon = draw;
    if (waiting) return;
    void engine.whenNotBooting().then(() => {
      const latest = this.pendingFavicon;
      this.pendingFavicon = null;
      if (latest && this.linkElement && this.canvas) this.linkElement.href = latest();
    });
  }

  /** Generate a favicon data URL using canvas */
  private generateFaviconDataUrl(bg: number | null, backgroundColor: string): string {
    if (!this.canvas || !this.ctx) return "";

    return renderGlucoseIcon({
      // Format BG with user's unit preference
      text: bg !== null ? String(formatBg(bg)) : null,
      bgColor: backgroundColor,
      fgColor: resolveCssVar("--foreground"),
      size: 32,
      radius: 6,
    });
  }

  /** Reset to original favicon and title */
  reset(): void {
    if (!browser) return;

    this.stopFlashing();
    this.lastFavicon = null;

    if (this.originalTitle) {
      document.title = this.originalTitle;
    }

    if (this.linkElement && this.originalFavicon) {
      this.pendingFavicon = null;
      this.linkElement.href = this.originalFavicon;
    }
  }

  /** Cleanup resources */
  destroy(): void {
    if (!browser) return;
    this.stopFlashing();
    this.classObserver?.disconnect();
    this.classObserver = null;
    this.lastFavicon = null;
    this.currentTitle = "";
    this.pendingFavicon = null;
    this.canvas = null;
    this.ctx = null;
    this.initialized = false;
  }

  /** Check if flashing is active */
  get isFlashing(): boolean {
    return this.flashInterval !== null;
  }
}

/**
 * Singleton instance for global access.
 *
 * On the server this is one object shared by every concurrent request. That is only safe because it
 * holds nothing but DOM handles and the last values it painted, and every method that writes them
 * returns early when `browser` is false. Keep that guard on anything new here: a server-side write
 * would leak one tenant's glucose value into another's title.
 */
let instance: TitleFaviconService | null = null;

/** Get the singleton TitleFaviconService instance */
export function getTitleFaviconService(): TitleFaviconService {
  if (!instance) {
    instance = new TitleFaviconService();
  }
  return instance;
}
