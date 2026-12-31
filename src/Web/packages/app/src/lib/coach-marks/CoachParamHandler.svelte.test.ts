import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { shownAddress } from "#lib/navigation/shown-address.js";
import { livePage, reloadPageData } from "#lib/test-stubs/live-page.js";

const startSequence = vi.hoisted(() => vi.fn());

vi.mock("@nocturne/coach", () => ({
  getCoachMarkContext: () => ({ clearQuiet: () => {}, startSequence }),
}));

import CoachParamHandler from "./CoachParamHandler.svelte";

/** Longer than the wait before a sequence starts. */
const startWait = () => new Promise((resolve) => setTimeout(resolve, 150));

beforeEach(() => {
  startSequence.mockReset();
});

describe("CoachParamHandler", () => {
  it("strips the coach param from the URL and starts its sequence", async () => {
    livePage("http://sam.localhost/reports?range=7d&coach=agp-tour");

    await render(CoachParamHandler);

    await vi.waitFor(() => expect(startSequence).toHaveBeenCalledWith("agp-tour"));
    expect(shownAddress().href).toBe("http://sam.localhost/reports?range=7d");
  });

  it("does not start the sequence again when the page loads its data again", async () => {
    livePage("http://sam.localhost/reports?coach=agp-tour");
    await render(CoachParamHandler);
    await vi.waitFor(() => expect(startSequence).toHaveBeenCalledOnce());

    reloadPageData();
    await startWait();

    expect(startSequence).toHaveBeenCalledOnce();
  });

  it("does nothing for a URL without the param", async () => {
    livePage("http://sam.localhost/reports?range=7d");

    await render(CoachParamHandler);
    await startWait();

    expect(shownAddress().href).toBe("http://sam.localhost/reports?range=7d");
    expect(startSequence).not.toHaveBeenCalled();
  });
});
