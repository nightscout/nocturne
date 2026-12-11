import { afterEach, describe, expect, it, vi } from "vitest";
import { copyDeferredToClipboard } from "#lib/utils/index.js";

/** Stands in for the browser's ClipboardItem, keeping what it was given to write. */
class FakeClipboardItem {
  constructor(readonly items: Record<string, Promise<Blob>>) {}
}

/**
 * A clipboard whose `write` reads each deferred item, as the browser does, and fails as it does
 * when one rejects.
 */
function clipboard() {
  const written: string[] = [];
  return {
    written,
    write: vi.fn(async (items: FakeClipboardItem[]) => {
      for (const item of items) written.push(await (await item.items["text/plain"]).text());
    }),
    writeText: vi.fn(async (text: string) => {
      written.push(text);
    }),
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("copyDeferredToClipboard", () => {
  it("starts the write at once, with the text still to come", async () => {
    const board = clipboard();
    vi.stubGlobal("navigator", { clipboard: board });
    vi.stubGlobal("ClipboardItem", FakeClipboardItem);
    let resolve!: (text: string) => void;

    const copied = copyDeferredToClipboard(new Promise((r) => (resolve = r)));

    expect(board.write).toHaveBeenCalledOnce();
    resolve("https://example.test/clock/1");
    expect(await copied).toBe(true);
    expect(board.written).toEqual(["https://example.test/clock/1"]);
    expect(board.writeText).not.toHaveBeenCalled();
  });

  it("copies nothing when the text fails", async () => {
    const board = clipboard();
    vi.stubGlobal("navigator", { clipboard: board });
    vi.stubGlobal("ClipboardItem", FakeClipboardItem);

    expect(await copyDeferredToClipboard(Promise.reject(new Error("not saved")))).toBe(false);
    expect(board.written).toEqual([]);
  });

  it("leaves no rejection unhandled when the write is refused before the text fails", async () => {
    const board = clipboard();
    board.write.mockRejectedValue(new DOMException("Document is not focused.", "NotAllowedError"));
    vi.stubGlobal("navigator", { clipboard: board });
    vi.stubGlobal("ClipboardItem", FakeClipboardItem);
    const unhandled: unknown[] = [];
    const record = (reason: unknown) => unhandled.push(reason);
    process.on("unhandledRejection", record);
    try {
      let fail!: (error: Error) => void;
      const copied = copyDeferredToClipboard(new Promise<string>((_, reject) => (fail = reject)));

      expect(await copied).toBe(false);
      fail(new Error("not saved"));
      await new Promise((resolve) => setTimeout(resolve, 10));

      expect(unhandled).toEqual([]);
    } finally {
      process.off("unhandledRejection", record);
    }
  });

  it("waits for the text and writes it where ClipboardItem is missing", async () => {
    const board = clipboard();
    vi.stubGlobal("navigator", { clipboard: board });
    vi.stubGlobal("ClipboardItem", undefined);

    expect(await copyDeferredToClipboard(Promise.resolve("link"))).toBe(true);
    expect(board.writeText).toHaveBeenCalledWith("link");
    expect(await copyDeferredToClipboard(Promise.reject(new Error("not saved")))).toBe(false);
    expect(board.written).toEqual(["link"]);
  });

  it("is false where the browser refuses the write or has no clipboard", async () => {
    const board = clipboard();
    board.write.mockRejectedValue(new DOMException("Not allowed", "NotAllowedError"));
    vi.stubGlobal("navigator", { clipboard: board });
    vi.stubGlobal("ClipboardItem", FakeClipboardItem);
    expect(await copyDeferredToClipboard(Promise.resolve("link"))).toBe(false);

    vi.stubGlobal("navigator", {});
    expect(await copyDeferredToClipboard(Promise.resolve("link"))).toBe(false);
  });
});
