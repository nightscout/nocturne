<script lang="ts">
  interface Props {
    refresh: () => Promise<unknown>;
    /** Whether the last read failed. Read after `refresh` settles. */
    failed: () => boolean;
    /**
     * How long after the last read the next one is due, or undefined while there is nothing to
     * watch. `failures` is the count of reads in a row that failed.
     */
    delayMs: (failures: number, now: number) => number | undefined;
  }

  let { refresh, failed, delayMs }: Props = $props();

  let failures = $state(0);
  let reads = $state(0);
  // The data on screen was read when this mounted.
  let lastRead = Date.now();
  let reading = false;

  async function read() {
    if (reading) return;
    reading = true;
    try {
      await refresh();
    } catch {
      // `failed` says so.
    }
    reading = false;
    lastRead = Date.now();
    failures = failed() ? failures + 1 : 0;
    reads += 1;
  }

  // The next read is timed from the last one, so a change of rate neither loses the time already
  // waited nor waits a full slow interval before the first fast read.
  $effect(() => {
    void reads;
    const delay = delayMs(failures, Date.now());
    if (delay === undefined) return;

    let timer: ReturnType<typeof setTimeout> | undefined;
    const arm = () => {
      timer = setTimeout(() => void read(), Math.max(0, lastRead + delay - Date.now()));
    };

    // A hidden tab shows nobody anything: no reads while hidden. On return the read that fell due
    // meanwhile runs at once, and one not yet due keeps its time, so the wait after failed reads holds.
    function onVisibilityChange() {
      clearTimeout(timer);
      if (!document.hidden) arm();
    }

    if (!document.hidden) arm();
    document.addEventListener("visibilitychange", onVisibilityChange);
    return () => {
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisibilityChange);
    };
  });
</script>
