import { describe, expect, it, vi } from "vitest";
import { installPrintFitFallback, printReport, ReportPrintContext } from "./report-print.svelte";
import { millimetresToPx, paperContentWidthMm, type PrintOrientation } from "./paper";

describe("report print preparation", () => {
  it("cancels printing when the prepared report unmounts during layout settling", async () => {
    const print = vi.spyOn(window, "print").mockImplementation(() => {});
    const context = new ReportPrintContext();
    const dispose = context.providePreparation(async () => {});
    const version = context.preparationVersion;
    try {
      const run = printReport(
        () => context.prepare(),
        () => context.preparationVersion === version
      );
      await vi.waitFor(() =>
        expect(document.documentElement.style.getPropertyValue("--report-print-width")).not.toBe("")
      );
      dispose();
      await expect(run).rejects.toThrow("Report changed before printing");
      expect(print).not.toHaveBeenCalled();
      expect(document.documentElement.style.getPropertyValue("--report-print-width")).toBe("");
    } finally {
      print.mockRestore();
    }
  });

  it("waits for every part of the report that prepares, not only the last one", async () => {
    const context = new ReportPrintContext();
    let release!: () => void;
    const first = new Promise<void>((resolve) => (release = resolve));
    context.providePreparation(() => first);
    context.providePreparation(async () => {});

    let prepared = false;
    const preparing = context.prepare().then(() => (prepared = true));
    await new Promise((r) => setTimeout(r, 20));
    expect(prepared).toBe(false);

    release();
    await preparing;
    expect(prepared).toBe(true);
  });

  it("stops preparing a part of the report once it is disposed", async () => {
    const context = new ReportPrintContext();
    const kept = vi.fn(async () => {});
    const gone = vi.fn(async () => {
      throw new Error("Year overview is unavailable");
    });
    context.providePreparation(kept);
    const dispose = context.providePreparation(gone);

    dispose();
    await expect(context.prepare()).resolves.toBeUndefined();
    expect(kept).toHaveBeenCalledTimes(1);
    expect(gone).not.toHaveBeenCalled();
  });

  it("does not open the print dialog when preparation fails", async () => {
    const print = vi.spyOn(window, "print").mockImplementation(() => {});
    try {
      await expect(
        printReport(async () => {
          throw new Error("Incomplete year");
        })
      ).rejects.toThrow("Incomplete year");
      expect(print).not.toHaveBeenCalled();
    } finally {
      print.mockRestore();
    }
  });
});

describe("the paper's orientation", () => {
  it.each<PrintOrientation>(["portrait", "landscape"])(
    "lays a %s report out at that sheet's width while it prints",
    async (orientation) => {
      const root = document.createElement("div");
      root.dataset.reportRoot = "";
      document.body.append(root);
      let printedAt = 0;
      const print = vi.spyOn(window, "print").mockImplementation(() => {
        printedAt = root.getBoundingClientRect().width;
      });
      try {
        await printReport(undefined, undefined, orientation);
        expect(printedAt).toBeCloseTo(millimetresToPx(paperContentWidthMm(orientation)), 0);
      } finally {
        print.mockRestore();
        root.remove();
      }
    }
  );

  it.each<[PrintOrientation, boolean]>([
    ["portrait", true],
    ["landscape", false],
  ])("the browser's own Print scales an 800px chart in %s: %s", (orientation, scaled) => {
    const root = document.createElement("div");
    root.innerHTML = '<svg style="width: 800px; height: 100px; display: block"></svg>';
    document.body.append(root);
    const dispose = installPrintFitFallback(
      () => root,
      () => orientation
    );
    try {
      window.dispatchEvent(new Event("beforeprint"));
      expect(root.querySelector("svg")!.style.width).toBe(scaled ? "100%" : "800px");
    } finally {
      window.dispatchEvent(new Event("afterprint"));
      dispose();
      root.remove();
    }
  });
});
