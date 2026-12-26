const FRAME = "vitest-iframe";

/** How long a frame gets to navigate, which is when Playwright learns its name. */
export const NAME_LIMIT_MS = 10_000;

/**
 * The test frame of `page` once Playwright knows its name, or undefined past the limit or once the
 * page closes.
 */
function namedFrame(page) {
  return new Promise((resolve) => {
    const look = () => {
      const frame = page.frame(FRAME);
      if (frame) done(frame);
    };
    const timer = setTimeout(() => done(), NAME_LIMIT_MS);
    const gone = () => done();
    function done(frame) {
      clearTimeout(timer);
      page.off("framenavigated", look);
      page.off("close", gone);
      resolve(frame);
    }
    page.on("framenavigated", look);
    page.on("close", gone);
    look();
  });
}

/**
 * Vitest's Playwright provider, with a click, a key or a drag waiting for the test frame's name. A
 * frame that is attached has no name for Playwright until it hears of its navigation. Vitest asks
 * for the frame by name once and then waits for a frame to attach, which one attached already never
 * does, so on a loaded machine the action fails with `Cannot find "vitest-iframe" on the page`. It
 * can go once Vitest's `frame()` in `@vitest/browser-playwright` waits for the name itself.
 *
 * @param {import("vitest/node").BrowserProviderOption} provider
 * @returns {import("vitest/node").BrowserProviderOption}
 */
export function awaitingFrameName(provider) {
  return {
    ...provider,
    providerFactory(project) {
      const made = provider.providerFactory(project);
      const contextOf = made.getCommandsContext.bind(made);
      made.getCommandsContext = (sessionId) => {
        const context = contextOf(sessionId);
        const vitestFrame = context.frame;
        // Vitest's own lookup words the error of a frame that never comes.
        context.frame = async () => (await namedFrame(context.page)) ?? vitestFrame();
        return context;
      };
      return made;
    },
  };
}
