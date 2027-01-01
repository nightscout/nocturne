/**
 * Runs in the page. Every entry names something that would be photographed mid-flight; an empty
 * result is the only proof the route finished loading. The theme alone is no proof of hydration:
 * mode-watcher applies it from an inline head script, before the page is live, and a prepare step
 * that clicks earlier than hydration clicks markup with no handlers.
 */
export function unsettled(dark: boolean): string[] {
  const reasons: string[] = [];
  if (!("hydrated" in document.documentElement.dataset)) reasons.push("not hydrated");
  if (document.documentElement.classList.contains("dark") !== dark)
    reasons.push("theme not applied");
  if (document.fonts.status !== "loaded") reasons.push("fonts still loading");
  // A site that has never received a reading holds the glucose indicators' placeholder for good,
  // so inside one it is a steady state rather than a load in progress.
  const skeletons = document.querySelectorAll(
    ".animate-pulse:not([data-slot=glucose-value-indicator] *)"
  ).length;
  if (skeletons > 0) reasons.push(`${skeletons} skeleton placeholders`);
  // A setup box waits for an app's first upload until it arrives, which on a seeded site is never.
  const spinners = document.querySelectorAll(".animate-spin:not([data-waiting-for-data] *)").length;
  if (spinners > 0) reasons.push(`${spinners} spinners`);
  if (/\bLoading\b/.test(document.body.innerText)) reasons.push('"Loading" still on screen');
  if (/\bFailed to load\b/.test(document.body.innerText)) reasons.push("a load error on screen");
  // The kill switch leaves ineligible marks in the DOM as display:none, so only a visible one
  // means it broke.
  const marks = document.querySelectorAll(".coach-popover, .coach-hotspot");
  if ([...marks].some((mark) => mark.checkVisibility())) {
    reasons.push("coach mark on screen");
  }
  const artwork = [
    ...document.querySelectorAll(
      ".nwc-frame canvas, [data-slot=avatar-fallback][data-variant=wash], [data-slot=avatar-fallback] canvas"
    ),
  ].filter((element) => {
    const box = element.getBoundingClientRect();
    const onScreen =
      box.bottom > 0 && box.top < innerHeight && box.right > 0 && box.left < innerWidth;
    return onScreen && element.checkVisibility();
  });
  // A watercolour artwork's canvas is blank until its still or first frame lands. Copying it onto
  // a scratch canvas reads its pixels without taking a context of its own, which would lock it to
  // one kind and break the player. On a page from the server the still is an element under the
  // canvas instead, one for each surface, and the canvas stays blank for as long as it is there.
  const sample = document.createElement("canvas");
  sample.width = sample.height = 16;
  const pen = sample.getContext("2d", { willReadFrequently: true });
  const blank = artwork.filter((canvas) => {
    if (!pen || !(canvas instanceof HTMLCanvasElement)) return false;
    const stills = canvas.parentElement?.querySelectorAll(".nwc-still") ?? [];
    const shown = [...stills].find((still) => still.checkVisibility());
    if (shown) {
      const image = shown.querySelector("img");
      return image !== null && !(image.complete && image.naturalWidth > 0);
    }
    if (canvas.width < 2) return false;
    pen.clearRect(0, 0, 16, 16);
    pen.drawImage(canvas, 0, 0, 16, 16);
    const pixels = pen.getImageData(0, 0, 16, 16).data;
    for (let alpha = 3; alpha < pixels.length; alpha += 4) if (pixels[alpha] > 0) return false;
    return true;
  }).length;
  if (blank > 0) reasons.push(`${blank} artwork not painted`);
  // The wash behind a person's initials mounts seconds after the page.
  const unwashed = artwork.filter(
    (avatar) => avatar.matches("[data-slot=avatar-fallback]") && !avatar.querySelector("canvas")
  ).length;
  if (unwashed > 0) reasons.push(`${unwashed} avatars without their wash`);
  return reasons;
}
