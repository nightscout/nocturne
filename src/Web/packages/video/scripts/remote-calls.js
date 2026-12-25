/** The app's remote function calls on a live page, as a capture sees them. */
export const isRemote = (url) => url.pathname.startsWith("/_app/remote/");

/**
 * Watches the calls of `page`. `quiet()` resolves once none has been in flight for a while: a page
 * the app opened itself never loads again, so its load state says nothing. It throws when the calls
 * do not end, since what they would have answered is missing from the capture. `stop()` ends the
 * watch.
 */
export function watchRemoteCalls(page) {
  const pending = new Set();
  let quietSince = Date.now();
  const start = (request) => isRemote(new URL(request.url())) && pending.add(request);
  const end = (request) => {
    if (pending.delete(request) && pending.size === 0) quietSince = Date.now();
  };
  page.on("request", start);
  page.on("requestfinished", end);
  page.on("requestfailed", end);
  return {
    async quiet() {
      const deadline = Date.now() + 120_000;
      quietSince = Date.now();
      while (pending.size > 0 || Date.now() - quietSince < 800) {
        if (Date.now() > deadline)
          throw new Error(
            `still waiting for ${[...pending].map((request) => request.url()).join(", ")}`
          );
        await page.waitForTimeout(100);
      }
    },
    stop() {
      page.off("request", start);
      page.off("requestfinished", end);
      page.off("requestfailed", end);
    },
  };
}
