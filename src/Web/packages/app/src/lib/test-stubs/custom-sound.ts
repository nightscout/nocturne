import { uploadCustomSound, type CustomAlarmSound } from "#lib/audio/alarm-sounds.js";

/** A tenth of a second of 8 kHz mono 16-bit silence. */
export function silentWav(): Uint8Array<ArrayBuffer> {
  const samples = 800;
  const bytes = new Uint8Array(44 + samples * 2);
  const view = new DataView(bytes.buffer);
  const ascii = (offset: number, text: string) =>
    [...text].forEach((c, i) => view.setUint8(offset + i, c.charCodeAt(0)));
  ascii(0, "RIFF");
  view.setUint32(4, 36 + samples * 2, true);
  ascii(8, "WAVE");
  ascii(12, "fmt ");
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true);
  view.setUint16(22, 1, true);
  view.setUint32(24, 8000, true);
  view.setUint32(28, 16000, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  ascii(36, "data");
  view.setUint32(40, samples * 2, true);
  return bytes;
}

/** Stores a custom sound in this browser as an upload does, and returns it. */
export async function storeCustomSound(name: string): Promise<CustomAlarmSound> {
  return uploadCustomSound(new File([silentWav()], `${name}.wav`, { type: "audio/wav" }), name);
}
