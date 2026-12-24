import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { loadCustomSounds } from "#lib/audio/alarm-sounds.js";
import { silentWav, storeCustomSound } from "#lib/test-stubs/custom-sound.js";
import CustomSoundUpload from "./CustomSoundUpload.svelte";

/** The playability probe's own load timeout in alarm-sounds.ts. */
const PROBE_TIMEOUT_MS = 10_000;

async function upload(file: File) {
  await render(CustomSoundUpload);
  await page.getByRole("button", { name: "Upload sound" }).click();
  await page.getByLabelText("Audio file").upload(file);
  await page.getByRole("button", { name: "Upload", exact: true }).click();
}

const DB_NAME = "nocturne-audio";
const STORE_NAME = "custom-sounds";

function openStore(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open(DB_NAME, 1);
    request.onerror = () => reject(request.error);
    request.onsuccess = () => resolve(request.result);
  });
}

/** Writes a record the way another tab of this browser would. */
async function writeFromOtherTab(id: string): Promise<void> {
  const db = await openStore();
  await new Promise<void>((resolve, reject) => {
    const tx = db.transaction(STORE_NAME, "readwrite");
    tx.objectStore(STORE_NAME).put({
      id,
      name: id,
      fileName: `${id}.wav`,
      mimeType: "audio/wav",
      size: 1,
      dataUrl: "data:audio/wav;base64,",
      createdAt: new Date().toISOString(),
    });
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error);
  });
}

async function storedIds(): Promise<string[]> {
  const db = await openStore();
  return new Promise((resolve, reject) => {
    const request = db.transaction(STORE_NAME, "readonly").objectStore(STORE_NAME).getAllKeys();
    request.onerror = () => reject(request.error);
    request.onsuccess = () => resolve(request.result.map(String));
  });
}

const question = () => page.getByRole("alertdialog");
const answer = (name: string) => question().getByRole("button", { name }).click();

describe("CustomSoundUpload", () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("says the sounds stay in this browser", async () => {
    await render(CustomSoundUpload);
    await expect
      .element(page.getByText("Sounds stay in this browser. Your other devices do not get them."))
      .toBeVisible();
  });

  it("names the accepted formats and the size limit", async () => {
    await render(CustomSoundUpload);
    await expect
      .element(page.getByText("Formats: MP3, WAV, OGG, FLAC, WebM, M4A, AAC. Size limit: 5 MB."))
      .toBeVisible();
  });

  it(
    "keeps a sound another tab saved when this tab uploads or deletes",
    async () => {
      await render(CustomSoundUpload);
      await loadCustomSounds();
      const otherTab = `custom-other-${crypto.randomUUID()}`;
      await writeFromOtherTab(otherTab);

      const fileName = `alarm-${crypto.randomUUID()}.wav`;
      await page.getByRole("button", { name: "Upload sound" }).click();
      await page
        .getByLabelText("Audio file")
        .upload(new File([silentWav()], fileName, { type: "audio/wav" }));
      await page.getByRole("button", { name: "Upload", exact: true }).click();
      await expect
        .element(page.getByText(`${fileName} •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();
      expect(await storedIds()).toContain(otherTab);

      await page
        .getByRole("button", {
          name: `Delete ${fileName.replace(/\.wav$/, "")}`,
        })
        .click();
      await answer("Delete");
      await expect
        .poll(async () => (await loadCustomSounds()).some((s) => s.fileName === fileName))
        .toBe(false);
      expect(await storedIds()).toContain(otherTab);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it(
    "shows on the page that a delete failed and keeps the sound",
    async () => {
      const fileName = `alarm-${crypto.randomUUID()}.wav`;
      await upload(new File([silentWav()], fileName, { type: "audio/wav" }));
      await expect
        .element(page.getByText(`${fileName} •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();

      vi.spyOn(IDBDatabase.prototype, "transaction").mockImplementation(() => {
        throw new Error("storage is blocked");
      });
      await page
        .getByRole("button", {
          name: `Delete ${fileName.replace(/\.wav$/, "")}`,
        })
        .click();
      await answer("Delete");

      await expect
        .element(page.getByRole("alert"))
        .toMatchTextContent("Nocturne could not delete the sound. Try again.");
      await expect.element(page.getByText(`${fileName} •`)).toBeVisible();
      expect((await loadCustomSounds()).some((s) => s.fileName === fileName)).toBe(true);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it("does not show a rejected upload's message when the dialog opens again", async () => {
    await upload(new File(["notes"], "notes.txt", { type: "text/plain" }));
    await expect
      .element(page.getByText("Choose one of these formats", { exact: false }))
      .toBeVisible();

    await page.getByRole("button", { name: "Cancel" }).click();
    await page.getByRole("button", { name: "Upload sound" }).click();

    await expect.element(page.getByLabelText("Audio file")).toBeVisible();
    expect(page.getByText("Choose one of these formats", { exact: false }).elements()).toHaveLength(
      0
    );
  });

  it(
    "says the sound could not be saved when storage fails during an upload",
    async () => {
      await render(CustomSoundUpload);
      await loadCustomSounds();
      vi.spyOn(console, "error").mockImplementation(() => {});
      vi.spyOn(IDBDatabase.prototype, "transaction").mockImplementation(() => {
        throw new Error("storage is blocked");
      });
      const fileName = `alarm-${crypto.randomUUID()}.wav`;

      await page.getByRole("button", { name: "Upload sound" }).click();
      await page
        .getByLabelText("Audio file")
        .upload(new File([silentWav()], fileName, { type: "audio/wav" }));
      await page.getByRole("button", { name: "Upload", exact: true }).click();

      await expect
        .element(
          page.getByText("Nocturne could not save the sound. Delete a sound and try again.", {
            exact: true,
          }),
          { timeout: PROBE_TIMEOUT_MS + 5_000 }
        )
        .toBeVisible();
      expect((await loadCustomSounds()).some((s) => s.fileName === fileName)).toBe(false);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it("starts a reopened dialog without the file of a cancelled upload", async () => {
    await upload(new File(["notes"], "old-notes.txt", { type: "text/plain" }));
    await expect.element(page.getByText("old-notes.txt (")).toBeVisible();

    await page.getByRole("button", { name: "Cancel" }).click();
    await page.getByRole("button", { name: "Upload sound" }).click();

    await expect.element(page.getByLabelText("Audio file")).toBeVisible();
    expect(page.getByText("old-notes.txt (").elements()).toHaveLength(0);
    await expect.element(page.getByRole("button", { name: "Upload", exact: true })).toBeDisabled();
    await expect.element(page.getByLabelText("Display name")).toHaveValue("");
  });

  it(
    "keeps Stop on the sound that is playing when another one is started",
    async () => {
      const first = `a-${crypto.randomUUID()}`;
      const second = `b-${crypto.randomUUID()}`;
      await upload(new File([silentWav()], `${first}.wav`, { type: "audio/wav" }));
      await expect
        .element(page.getByText(`${first}.wav •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();
      await page.getByRole("button", { name: "Upload sound" }).click();
      await page
        .getByLabelText("Audio file")
        .upload(new File([silentWav()], `${second}.wav`, { type: "audio/wav" }));
      await page.getByRole("button", { name: "Upload", exact: true }).click();
      await expect
        .element(page.getByText(`${second}.wav •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();

      vi.stubGlobal(
        "Audio",
        class {
          volume = 1;
          onended: (() => void) | null = null;
          onerror: (() => void) | null = null;
          #src: string;
          constructor(src = "") {
            this.#src = src;
          }
          set src(value: string) {
            this.#src = value;
            if (value === "") setTimeout(() => this.onerror?.(), 100);
          }
          get src() {
            return this.#src;
          }
          #interrupt: ((reason: DOMException) => void) | null = null;
          play() {
            return new Promise<void>((_resolve, reject) => {
              this.#interrupt = reject;
            });
          }
          pause() {
            this.#interrupt?.(new DOMException("interrupted", "AbortError"));
          }
        }
      );

      const vibrate = vi.spyOn(navigator, "vibrate");
      await page.getByRole("button", { name: `Play ${first}` }).click();
      await expect.element(page.getByRole("button", { name: "Stop" })).toBeVisible();
      await page.getByRole("button", { name: `Play ${second}` }).click();
      await new Promise((resolve) => setTimeout(resolve, 400));

      await expect.element(page.getByRole("button", { name: `Play ${first}` })).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Stop" })).toBeVisible();
      expect(page.getByRole("button", { name: `Play ${second}` }).elements()).toHaveLength(0);
      expect(vibrate.mock.calls.at(-1)?.[0]).not.toBe(0);
      expect(page.getByRole("alert").elements()).toHaveLength(0);
    },
    2 * PROBE_TIMEOUT_MS
  );

  it(
    "stores a playable WAV",
    async () => {
      const fileName = `alarm-${crypto.randomUUID()}.wav`;
      await upload(new File([silentWav()], fileName, { type: "audio/wav" }));

      await expect
        .element(page.getByText(`${fileName} •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();

      const stored = (await loadCustomSounds()).find((s) => s.fileName === fileName);
      expect(stored).toBeDefined();
      expect(stored!.mimeType).toBe("audio/wav");
      expect(stored!.dataUrl).toMatch(/^data:audio\/wav;base64,/);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it(
    "deletes a stored sound from the list and from storage when the person confirms",
    async () => {
      const fileName = `alarm-${crypto.randomUUID()}.wav`;
      await upload(new File([silentWav()], fileName, { type: "audio/wav" }));
      await expect
        .element(page.getByText(`${fileName} •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();

      await page
        .getByRole("button", {
          name: `Delete ${fileName.replace(/\.wav$/, "")}`,
        })
        .click();
      await answer("Delete");

      await expect
        .poll(async () => (await loadCustomSounds()).some((s) => s.fileName === fileName))
        .toBe(false);
      await expect.element(page.getByText(`${fileName} •`)).not.toBeInTheDocument();
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it(
    "keeps a stored sound when the person does not confirm the delete",
    async () => {
      const fileName = `alarm-${crypto.randomUUID()}.wav`;
      await upload(new File([silentWav()], fileName, { type: "audio/wav" }));
      await expect
        .element(page.getByText(`${fileName} •`), {
          timeout: PROBE_TIMEOUT_MS + 5_000,
        })
        .toBeVisible();

      await page
        .getByRole("button", {
          name: `Delete ${fileName.replace(/\.wav$/, "")}`,
        })
        .click();
      await answer("Cancel");
      await expect.element(question()).not.toBeInTheDocument();

      expect((await loadCustomSounds()).some((s) => s.fileName === fileName)).toBe(true);
      await expect.element(page.getByText(`${fileName} •`)).toBeVisible();
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it(
    "warns first and names the profiles that use a custom sound when it is deleted",
    async () => {
      const sound = await storeCustomSound(`used-${crypto.randomUUID()}`);
      await render(CustomSoundUpload, {
        profiles: [
          { id: "a", name: "Night high", audio: { soundId: sound.id } },
          { id: "b", name: "Urgent Low", audio: { soundId: sound.id } },
          { id: "c", name: "Low", audio: { soundId: "chime" } },
        ],
      });

      await page.getByRole("button", { name: `Delete ${sound.name}` }).click();

      await expect.element(question()).toMatchTextContent(`Delete "${sound.name}"?`);
      await expect
        .element(question())
        .toMatchTextContent(
          `These profiles use it: Night high, Urgent Low. They play the default sound instead. This cannot be undone.`
        );
      expect((await loadCustomSounds()).some((s) => s.id === sound.id)).toBe(true);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it(
    "deletes a custom sound that no profile uses without naming any profile",
    async () => {
      const sound = await storeCustomSound(`unused-${crypto.randomUUID()}`);
      await render(CustomSoundUpload, {
        profiles: [{ id: "c", name: "Low", audio: { soundId: "chime" } }],
      });

      await page.getByRole("button", { name: `Delete ${sound.name}` }).click();

      await expect.element(question()).toMatchTextContent("This cannot be undone.");
      expect(question().element().textContent).not.toContain("profiles");
      await answer("Delete");
      await expect
        .poll(async () => (await loadCustomSounds()).some((s) => s.id === sound.id))
        .toBe(false);
    },
    PROBE_TIMEOUT_MS + 10_000
  );

  it("rejects a file that is not a supported format", async () => {
    await upload(new File(["notes"], "notes.txt", { type: "text/plain" }));
    await expect
      .element(page.getByText("Choose one of these formats: MP3, WAV, OGG, FLAC, WebM, M4A, AAC"))
      .toBeVisible();
  });

  it("rejects a file over the size limit", async () => {
    await upload(
      new File([new Uint8Array(5 * 1024 * 1024 + 1)], "long.mp3", {
        type: "audio/mpeg",
      })
    );
    await expect.element(page.getByText("The file is larger than 5 MB")).toBeVisible();
  });

  it("rejects a file the browser cannot decode", async () => {
    await upload(new File(["not audio"], "broken.flac", { type: "" }));
    await expect
      .element(
        page.getByText("Nocturne cannot play this file. Make sure it is a valid audio file.")
      )
      .toBeVisible();
  });

  it("gives up on a file that never finishes loading", async () => {
    let loading = false;
    vi.stubGlobal(
      "Audio",
      class {
        set src(_: string) {}
        load() {
          loading = true;
        }
      }
    );
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });

    await upload(new File([silentWav()], "stalled.wav", { type: "audio/wav" }));
    await vi.waitFor(() => expect(loading).toBe(true));
    await vi.advanceTimersByTimeAsync(PROBE_TIMEOUT_MS);

    await expect.element(page.getByText("The file took too long to load.")).toBeVisible();
  });
});
