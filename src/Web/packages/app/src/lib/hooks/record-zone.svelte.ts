/**
 * The zone the times of a page's records are read and entered in, for the charts and dialogs that
 * the dashboard and a report share. The dashboard is on the viewer's clock and sets none. A report
 * cuts its days on the patient's zone, so a report that sets it shows and takes every time there.
 */
import { getContext, setContext } from "svelte";

const KEY = "nocturne:app:record-zone";

interface RecordZone {
  /** The IANA zone, or undefined for the viewer's own. */
  readonly current: string | undefined;
}

const VIEWER: RecordZone = { current: undefined };

/** Call while the page initialises; `zone` is read live. */
export function setRecordZone(zone: () => string | undefined): void {
  setContext<RecordZone>(KEY, {
    get current() {
      return zone();
    },
  });
}

/** Call while a component initialises, and read `current` where a time is shown or taken. */
export function getRecordZone(): RecordZone {
  return getContext<RecordZone | undefined>(KEY) ?? VIEWER;
}
