import { render } from "vitest-browser-svelte";
import { expect, it, vi } from "vitest";
import {
  artworkLoaded,
  releaseWatercolour,
  resetWatercolour,
} from "#lib/test-stubs/watercolour-deferral.svelte.js";
import WizardProgress from "./WizardProgress.svelte";

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

const steps = [
  { id: "kind", label: "Kind" },
  { id: "limit", label: "Limit" },
];

it("marks a finished step with a check, and with a wash once the first-interaction window is over", async () => {
  resetWatercolour();
  const { container } = await render(WizardProgress, {
    steps,
    current: 1,
    reached: 1,
    onJump: () => {},
  });

  // Settles an import that was asked for too early.
  await new Promise((resolve) => setTimeout(resolve, 100));
  expect(container.querySelector("canvas")).toBeNull();
  const checks = [...container.querySelectorAll("ol svg")].map((check) =>
    check.parentElement?.classList.contains("opacity-100")
  );
  expect(checks).toEqual([true, false]);

  releaseWatercolour();
  await artworkLoaded();

  await vi.waitFor(() => expect(container.querySelector("canvas")).not.toBeNull());
});
