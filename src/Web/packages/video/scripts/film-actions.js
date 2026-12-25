import { watchRemoteCalls } from "./remote-calls.js";

/**
 * Performs a film's `do` actions in a live app, in film order, as `film()` performs them in a
 * render, so a capture records what the app answers after each one. `onAction(k)` is called before
 * the kth action (from 1), so a capture can tag the requests that action causes.
 */
export async function performFilmActions(page, film, onAction = () => {}) {
  const calls = watchRemoteCalls(page);
  let k = 0;
  for (const scene of film?.scenes ?? []) {
    for (const beat of scene.beats) {
      for (const spec of beat.do ?? []) {
        k++;
        onAction(k);
        const selector = spec.click ?? spec.type ?? spec.choose;
        let target = page.locator(`${selector} >> visible=true`);
        if (spec.click !== undefined && spec.text !== undefined)
          target = target.filter({ hasText: spec.text });
        target = target.first();
        if (spec.type !== undefined) await target.fill(spec.text);
        else if (spec.choose !== undefined) await target.selectOption(spec.value);
        else await target.click();
        await page.waitForTimeout(200);
        await calls.quiet();
      }
    }
  }
  calls.stop();
  return k;
}
